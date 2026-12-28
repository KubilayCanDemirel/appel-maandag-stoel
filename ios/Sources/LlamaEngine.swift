import Foundation
import llama

struct ChatMessage {
    let role: String
    let content: String
}

struct GenerationOptions {
    var maxTokens = 1024
    var temperature: Float = 0.7
    var topP: Float = 0.95
    var topK: Int32 = 40
    var minP: Float = 0.05
    var repeatPenalty: Float = 1.0
    var seed: UInt32?
}

struct GenerationStats {
    var promptTokens = 0
    var cachedTokens = 0
    var completionTokens = 0
    var promptSeconds = 0.0
    var generationSeconds = 0.0
    var finishReason = "stop"

    var tokensPerSecond: Double {
        generationSeconds > 0 ? Double(completionTokens) / generationSeconds : 0
    }
}

enum GenerationEvent {
    case text(String)
    case done(GenerationStats)
}

struct EngineError: LocalizedError {
    let message: String
    init(_ message: String) { self.message = message }
    var errorDescription: String? { message }
}

final class CancelFlag: @unchecked Sendable {
    private let lock = NSLock()
    private var value = false
    var isCancelled: Bool { lock.withLock { value } }
    func cancel() { lock.withLock { value = true } }
}

/// Wrapper rond llama.cpp. Alle llama-aanroepen lopen via één seriële queue,
/// zodat gelijktijdige verzoeken netjes op elkaar wachten.
final class LlamaEngine: @unchecked Sendable {
    private let queue = DispatchQueue(label: "llama.engine", qos: .userInitiated)
    private let lock = NSLock()

    // Alleen op `queue` gebruiken.
    private var model: OpaquePointer?
    private var context: OpaquePointer?
    private var vocab: OpaquePointer?
    private var batch: OpaquePointer?
    private var cached: [llama_token] = []

    // Beschermd door `lock`.
    private var _loadedModel: String?
    private var _contextSize = 0
    private var _isGenerating = false
    private var _current: CancelFlag?

    var loadedModel: String? { lock.withLock { _loadedModel } }
    var contextSize: Int { lock.withLock { _contextSize } }
    var isGenerating: Bool { lock.withLock { _isGenerating } }

    init() {
        llama_backend_init()
    }

    // MARK: - Laden

    func load(path: String, name: String, contextSize: Int) async throws {
        try await withCheckedThrowingContinuation { (cont: CheckedContinuation<Void, Error>) in
            queue.async {
                do {
                    try self.loadOnQueue(path: path, name: name, contextSize: contextSize)
                    cont.resume()
                } catch {
                    cont.resume(throwing: error)
                }
            }
        }
    }

    func unload() async {
        cancelCurrent()
        await withCheckedContinuation { (cont: CheckedContinuation<Void, Never>) in
            queue.async {
                self.freeOnQueue()
                cont.resume()
            }
        }
    }

    func cancelCurrent() {
        lock.withLock { _current }?.cancel()
    }

    private func freeOnQueue() {
        if let batch { llama_batch_ext_free(batch) }
        if let context { llama_free(context) }
        if let model { llama_model_free(model) }
        batch = nil
        context = nil
        model = nil
        vocab = nil
        cached = []
        lock.withLock {
            _loadedModel = nil
            _contextSize = 0
        }
    }

    private func loadOnQueue(path: String, name: String, contextSize: Int) throws {
        if loadedModel == name && self.contextSize > 0 { return }
        freeOnQueue()

        var modelParams = llama_model_default_params()
        #if targetEnvironment(simulator)
        modelParams.n_gpu_layers = 0
        #else
        modelParams.n_gpu_layers = -1
        #endif

        guard let newModel = llama_model_load_from_file(path, modelParams) else {
            throw EngineError("Model '\(name)' kan niet worden geladen. Mogelijk is het beschadigd, te groot of niet ondersteund.")
        }

        let trained = Int(llama_model_n_ctx_train(newModel))
        let size = trained > 0 ? min(trained, contextSize) : contextSize
        // De A16 heeft 2 snelle kernen; meer threads levert vooral warmte op.
        let threads = Int32(max(1, min(4, ProcessInfo.processInfo.processorCount - 2)))

        var ctxParams = llama_context_default_params()
        ctxParams.n_ctx = UInt32(size)
        ctxParams.n_batch = 512
        ctxParams.n_ubatch = 512
        ctxParams.n_seq_max = 1
        ctxParams.n_threads = threads
        ctxParams.n_threads_batch = threads

        guard let newContext = llama_init_from_model(newModel, ctxParams) else {
            llama_model_free(newModel)
            throw EngineError("Te weinig geheugen voor '\(name)'. Kies een kleiner model of een kleinere context.")
        }

        model = newModel
        context = newContext
        vocab = llama_model_get_vocab(newModel)
        batch = llama_batch_ext_init(newContext)
        cached = []
        let actual = Int(llama_n_ctx(newContext))
        lock.withLock {
            _loadedModel = name
            _contextSize = actual
        }
    }

    // MARK: - Genereren

    func generate(messages: [ChatMessage], options: GenerationOptions, cancel: CancelFlag)
        -> AsyncThrowingStream<GenerationEvent, Error> {
        AsyncThrowingStream { continuation in
            continuation.onTermination = { _ in cancel.cancel() }
            queue.async {
                self.lock.withLock {
                    self._isGenerating = true
                    self._current = cancel
                }
                defer {
                    self.lock.withLock {
                        self._isGenerating = false
                        self._current = nil
                    }
                }
                do {
                    let stats = try self.run(messages: messages, options: options, cancel: cancel) {
                        continuation.yield(.text($0))
                    }
                    continuation.yield(.done(stats))
                    continuation.finish()
                } catch {
                    continuation.finish(throwing: error)
                }
            }
        }
    }

    private func run(messages: [ChatMessage], options: GenerationOptions, cancel: CancelFlag,
                     emit: (String) -> Void) throws -> GenerationStats {
        guard let context, let vocab else { throw EngineError("Er is geen model geladen.") }

        var stats = GenerationStats()
        if cancel.isCancelled {
            stats.finishReason = "cancelled"
            return stats
        }

        let nCtx = Int(llama_n_ctx(context))
        let tokens = try fitPrompt(messages: messages, nCtx: nCtx, maxTokens: options.maxTokens)
        stats.promptTokens = tokens.count

        // Hergebruik het deel van het gesprek dat al in het geheugen staat.
        var keep = 0
        while keep < cached.count && keep < tokens.count - 1 && cached[keep] == tokens[keep] { keep += 1 }
        let memory = llama_get_memory(context)
        if keep == 0 || !llama_memory_seq_rm(memory, 0, llama_pos(keep), -1) {
            llama_memory_clear(memory, true)
            keep = 0
        }
        cached = Array(tokens[0..<keep])
        stats.cachedTokens = keep

        let promptStart = Date()
        var position = keep
        while position < tokens.count {
            if cancel.isCancelled {
                stats.finishReason = "cancelled"
                return stats
            }
            let end = min(position + 512, tokens.count)
            try decode(Array(tokens[position..<end]), at: position, wantLogits: end == tokens.count)
            position = end
        }
        stats.promptSeconds = Date().timeIntervalSince(promptStart)

        let sampler = makeSampler(options, vocab: vocab)
        defer { llama_sampler_free(sampler) }

        var pending: [UInt8] = []
        let genStart = Date()
        stats.finishReason = "length"

        while stats.completionTokens < options.maxTokens && position < nCtx {
            if cancel.isCancelled {
                stats.finishReason = "cancelled"
                break
            }
            let token = llama_sampler_sample(sampler, context, -1)
            if llama_vocab_is_eog(vocab, token) {
                stats.finishReason = "stop"
                break
            }
            stats.completionTokens += 1
            pending.append(contentsOf: piece(token, vocab: vocab))
            let text = Self.takeValidUTF8(&pending)
            if !text.isEmpty { emit(text) }

            try decode([token], at: position, wantLogits: true)
            position += 1
        }
        if !pending.isEmpty { emit(String(decoding: pending, as: UTF8.self)) }
        stats.generationSeconds = Date().timeIntervalSince(genStart)
        return stats
    }

    private func decode(_ tokens: [llama_token], at start: Int, wantLogits: Bool) throws {
        guard let context, let batch else { throw EngineError("Er is geen model geladen.") }
        llama_batch_ext_clear(batch)
        for (offset, token) in tokens.enumerated() {
            let index = llama_batch_ext_add_token(batch, 0, token)
            guard index >= 0 else { throw EngineError("Interne fout: batch vol (\(index)).") }
            var pos = llama_pos(start + offset)
            _ = llama_batch_ext_set_pos(batch, index, &pos)
            _ = llama_batch_ext_set_output_logits(batch, index, wantLogits && offset == tokens.count - 1)
        }
        let result = llama_process(context, LLAMA_PROCESS_TYPE_DECODE, batch)
        guard result == 0 else {
            llama_memory_clear(llama_get_memory(context), true)
            cached = []
            throw EngineError("Rekenfout in het model (code \(result)). Stond de app op de achtergrond?")
        }
        cached.append(contentsOf: tokens)
    }

    /// Laat de oudste berichten weg tot de prompt in de context past.
    private func fitPrompt(messages: [ChatMessage], nCtx: Int, maxTokens: Int) throws -> [llama_token] {
        var current = messages
        let reserve = max(16, min(maxTokens, nCtx / 4))
        while true {
            let tokens = tokenize(try render(current))
            if tokens.isEmpty { throw EngineError("De prompt is leeg.") }
            if tokens.count + reserve <= nCtx { return tokens }
            let firstNonSystem = current.firstIndex { $0.role != "system" } ?? current.count
            guard current.count - firstNonSystem > 1 else {
                throw EngineError("De prompt is te lang: \(tokens.count) tokens, de context is \(nCtx).")
            }
            current.remove(at: firstNonSystem)
            // Een gesprek hoort met de gebruiker te beginnen.
            while current.count - firstNonSystem > 1 && current[firstNonSystem].role == "assistant" {
                current.remove(at: firstNonSystem)
            }
        }
    }

    private func render(_ messages: [ChatMessage]) throws -> String {
        let chat = messages.map {
            llama_chat_message(role: UnsafePointer(strdup($0.role)), content: UnsafePointer(strdup($0.content)))
        }
        defer {
            for message in chat {
                free(UnsafeMutableRawPointer(mutating: message.role))
                free(UnsafeMutableRawPointer(mutating: message.content))
            }
        }

        func apply(_ template: UnsafePointer<CChar>) -> String? {
            var size = messages.reduce(1024) { $0 + ($1.content.utf8.count + 64) * 2 }
            for _ in 0..<2 {
                var buffer = [CChar](repeating: 0, count: size)
                let written = Int(llama_chat_apply_template(template, chat, chat.count, true, &buffer, Int32(size)))
                if written < 0 { return nil }
                if written <= size {
                    return String(decoding: buffer[0..<written].map { UInt8(bitPattern: $0) }, as: UTF8.self)
                }
                size = written + 1
            }
            return nil
        }

        if let model, let template = llama_model_chat_template(model, nil), let text = apply(template) {
            return text
        }
        if let text = apply("chatml") { return text }
        throw EngineError("De chatopmaak van dit model wordt niet ondersteund.")
    }

    private func tokenize(_ text: String) -> [llama_token] {
        guard let vocab else { return [] }
        let length = Int32(text.utf8.count)
        var tokens = [llama_token](repeating: 0, count: Int(length) + 8)
        var count = llama_tokenize(vocab, text, length, &tokens, Int32(tokens.count), true, true)
        if count < 0 && count != Int32.min {
            tokens = [llama_token](repeating: 0, count: Int(-count))
            count = llama_tokenize(vocab, text, length, &tokens, Int32(tokens.count), true, true)
        }
        return count > 0 ? Array(tokens[0..<Int(count)]) : []
    }

    private func piece(_ token: llama_token, vocab: OpaquePointer) -> [UInt8] {
        var buffer = [CChar](repeating: 0, count: 64)
        var count = llama_token_to_piece(vocab, token, &buffer, Int32(buffer.count), 0, false)
        if count < 0 {
            buffer = [CChar](repeating: 0, count: Int(-count))
            count = llama_token_to_piece(vocab, token, &buffer, Int32(buffer.count), 0, false)
        }
        return count > 0 ? buffer[0..<Int(count)].map { UInt8(bitPattern: $0) } : []
    }

    private func makeSampler(_ o: GenerationOptions, vocab: OpaquePointer) -> UnsafeMutablePointer<llama_sampler> {
        let chain = llama_sampler_chain_init(llama_sampler_chain_default_params())!
        if o.temperature <= 0 {
            llama_sampler_chain_add(chain, llama_sampler_init_greedy())
            return chain
        }
        llama_sampler_chain_add(chain, llama_sampler_init_top_k(o.topK))
        if o.repeatPenalty > 0 && o.repeatPenalty != 1 {
            llama_sampler_chain_add(chain, llama_sampler_init_penalties(llama_vocab_n_tokens(vocab), 64, o.repeatPenalty, 0, 0))
        }
        llama_sampler_chain_add(chain, llama_sampler_init_top_p(o.topP, 1))
        llama_sampler_chain_add(chain, llama_sampler_init_min_p(o.minP, 1))
        llama_sampler_chain_add(chain, llama_sampler_init_temp(o.temperature))
        llama_sampler_chain_add(chain, llama_sampler_init_dist(o.seed ?? UInt32.random(in: 0..<UInt32.max)))
        return chain
    }

    /// Een emoji of é kan over twee tokens verdeeld zijn: bewaar onvolledige tekens voor later.
    static func takeValidUTF8(_ bytes: inout [UInt8]) -> String {
        var cut = bytes.count
        var i = bytes.count - 1
        var steps = 0
        while i >= 0 && steps < 4 {
            let b = bytes[i]
            if b & 0xC0 == 0x80 {
                i -= 1
                steps += 1
                continue
            }
            let need = b >= 0xF0 ? 4 : b >= 0xE0 ? 3 : b >= 0xC0 ? 2 : 1
            if need > bytes.count - i { cut = i }
            break
        }
        let text = String(decoding: bytes[0..<cut], as: UTF8.self)
        bytes.removeFirst(cut)
        return text
    }
}
