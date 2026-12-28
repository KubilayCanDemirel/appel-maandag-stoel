import Foundation
import UIKit
import os

/// De routes van de server. De chatroute volgt het OpenAI-formaat, zodat ook andere programma's werken.
final class API: @unchecked Sendable {
    private let app: AppModel
    private let engine: LlamaEngine

    init(app: AppModel, engine: LlamaEngine) {
        self.app = app
        self.engine = engine
    }

    func handle(_ connection: HTTPConnection) async {
        do {
            let request = try await connection.readRequest()
            try await route(request, connection)
        } catch {
            let status = (error as? HTTPError)?.status ?? 500
            let body: [String: Any] = ["error": ["message": error.localizedDescription, "code": status]]
            if connection.headersSent {
                try? await connection.sendEvent(body)
            } else {
                try? await connection.sendJSON(body, status: status)
            }
        }
        await connection.finish()
    }

    private func route(_ request: HTTPRequest, _ connection: HTTPConnection) async throws {
        if request.method == "GET" && request.path == "/health" {
            try await connection.sendJSON(["app": "iphone-ai", "ok": true])
            return
        }

        let token = await app.token
        guard Self.matches(request.headers["authorization"] ?? "", "Bearer \(token)") else {
            // Vertraging maakt het raden van de code onpraktisch.
            try? await Task.sleep(nanoseconds: 500_000_000)
            throw HTTPError(401, "Onjuiste toegangscode. Kijk in de app op de iPhone.")
        }

        switch (request.method, request.path) {
        case ("GET", "/v1/models"):
            try await connection.sendJSON(await modelList())
        case ("GET", "/api/status"):
            try await connection.sendJSON(await status())
        case ("POST", "/v1/chat/completions"):
            try await chat(request, connection)
        case ("POST", "/api/load"):
            let name = try await connection.readJSON(request)["model"] as? String ?? ""
            try await app.loadModel(name)
            try await connection.sendJSON(await status())
        case ("POST", "/api/unload"):
            await app.unloadModel()
            try await connection.sendJSON(await status())
        case ("POST", "/api/download"):
            let url = try await connection.readJSON(request)["url"] as? String ?? ""
            try await app.store.download(url)
            try await connection.sendJSON(await status())
        case ("POST", "/api/delete"):
            let name = try await connection.readJSON(request)["model"] as? String ?? ""
            try await app.deleteModel(name)
            try await connection.sendJSON(await status())
        case ("PUT", "/api/upload"):
            try await upload(request, connection)
        default:
            throw HTTPError(404, "Onbekend adres: \(request.method) \(request.path)")
        }
    }

    private static func matches(_ a: String, _ b: String) -> Bool {
        let x = Array(a.utf8), y = Array(b.utf8)
        guard x.count == y.count else { return false }
        return zip(x, y).reduce(UInt8(0)) { $0 | ($1.0 ^ $1.1) } == 0
    }

    // MARK: - Overzicht

    @MainActor
    private func modelList() -> [String: Any] {
        app.store.refresh()
        let data: [[String: Any]] = app.store.models.map {
            ["id": $0.name, "object": "model", "owned_by": "iphone", "size": $0.size, "loaded": $0.name == engine.loadedModel]
        }
        return ["object": "list", "data": data]
    }

    @MainActor
    private func status() -> [String: Any] {
        let thermal: String
        switch ProcessInfo.processInfo.thermalState {
        case .nominal: thermal = "normaal"
        case .fair: thermal = "warm"
        case .serious: thermal = "heet"
        case .critical: thermal = "oververhit"
        @unknown default: thermal = "onbekend"
        }
        let device = UIDevice.current
        var result: [String: Any] = [
            "model": engine.loadedModel ?? "",
            "loading": app.loadingModel ?? "",
            "context": engine.contextSize,
            "generating": engine.isGenerating,
            "thermal": thermal,
            "battery": device.batteryLevel < 0 ? -1 : Int((device.batteryLevel * 100).rounded()),
            "charging": device.batteryState == .charging || device.batteryState == .full,
            "memory_available": Int64(os_proc_available_memory()),
            "storage_available": ModelStore.freeSpace(),
        ]
        if let name = app.store.downloadName {
            result["download"] = ["model": name, "progress": app.store.downloadProgress] as [String: Any]
        }
        if let error = app.store.downloadError { result["download_error"] = error }
        return result
    }

    // MARK: - Chat

    private func chat(_ request: HTTPRequest, _ connection: HTTPConnection) async throws {
        let body = try await connection.readJSON(request)
        let messages = try Self.parseMessages(body["messages"])

        var options = GenerationOptions()
        if let n = (body["max_completion_tokens"] ?? body["max_tokens"]) as? NSNumber { options.maxTokens = max(1, min(32768, n.intValue)) }
        if let n = body["temperature"] as? NSNumber { options.temperature = n.floatValue }
        if let n = body["top_p"] as? NSNumber { options.topP = n.floatValue }
        if let n = body["top_k"] as? NSNumber { options.topK = Int32(clamping: n.intValue) }
        if let n = body["repeat_penalty"] as? NSNumber { options.repeatPenalty = n.floatValue }
        if let n = body["seed"] as? NSNumber { options.seed = UInt32(truncatingIfNeeded: n.int64Value) }

        let name = try await app.ensureModel(body["model"] as? String ?? "")

        let id = "chatcmpl-" + UUID().uuidString
        let created = Int(Date().timeIntervalSince1970)
        let stream = body["stream"] as? Bool ?? false
        let cancel = CancelFlag()
        connection.onDisconnect { cancel.cancel() }

        func chunk(_ delta: [String: Any], finish: String?) -> [String: Any] {
            ["id": id, "object": "chat.completion.chunk", "created": created, "model": name,
             "choices": [["index": 0, "delta": delta, "finish_reason": finish ?? NSNull()] as [String: Any]]]
        }

        await app.requestStarted()
        var text = ""
        var stats = GenerationStats()
        do {
            if stream {
                try await connection.sendHeaders(status: 200, type: "text/event-stream; charset=utf-8", length: nil)
                try await connection.sendEvent(chunk(["role": "assistant", "content": ""], finish: nil))
            }
            for try await event in engine.generate(messages: messages, options: options, cancel: cancel) {
                switch event {
                case .text(let piece):
                    if stream {
                        try await connection.sendEvent(chunk(["content": piece], finish: nil))
                    } else {
                        text += piece
                    }
                case .done(let result):
                    stats = result
                }
            }
        } catch {
            cancel.cancel()
            await app.requestFinished(nil)
            throw error
        }
        await app.requestFinished(stats)

        let usage: [String: Any] = [
            "prompt_tokens": stats.promptTokens,
            "completion_tokens": stats.completionTokens,
            "total_tokens": stats.promptTokens + stats.completionTokens,
        ]
        let timings: [String: Any] = [
            "cached_tokens": stats.cachedTokens,
            "prompt_seconds": stats.promptSeconds,
            "generation_seconds": stats.generationSeconds,
            "tokens_per_second": stats.tokensPerSecond,
        ]
        let finish = stats.finishReason == "length" ? "length" : "stop"
        if stream {
            var last = chunk([:], finish: finish)
            last["usage"] = usage
            last["timings"] = timings
            try await connection.sendEvent(last)
            try await connection.send(Data("data: [DONE]\n\n".utf8))
        } else {
            let message: [String: Any] = ["role": "assistant", "content": text]
            let choice: [String: Any] = ["index": 0, "message": message, "finish_reason": finish]
            let answer: [String: Any] = ["id": id, "object": "chat.completion", "created": created, "model": name,
                                         "choices": [choice], "usage": usage, "timings": timings]
            try await connection.sendJSON(answer)
        }
    }

    private static func parseMessages(_ raw: Any?) throws -> [ChatMessage] {
        guard let list = raw as? [[String: Any]], !list.isEmpty else { throw HTTPError(400, "'messages' ontbreekt.") }
        return try list.map { item in
            guard var role = item["role"] as? String else { throw HTTPError(400, "Een bericht mist 'role'.") }
            if role == "developer" { role = "system" }
            if let text = item["content"] as? String { return ChatMessage(role: role, content: text) }
            if let parts = item["content"] as? [[String: Any]] {
                guard parts.allSatisfy({ $0["type"] as? String == "text" }) else {
                    throw HTTPError(400, "Alleen tekst wordt ondersteund.")
                }
                return ChatMessage(role: role, content: parts.compactMap { $0["text"] as? String }.joined(separator: "\n"))
            }
            throw HTTPError(400, "Een bericht mist 'content'.")
        }
    }

    // MARK: - Upload

    private func upload(_ request: HTTPRequest, _ connection: HTTPConnection) async throws {
        guard let name = ModelStore.safeName(request.query["name"] ?? "") else {
            throw HTTPError(400, "Ongeldige bestandsnaam. Gebruik letters, cijfers, punt, - en _, eindigend op .gguf.")
        }
        guard await !app.store.contains(name) else { throw HTTPError(409, "'\(name)' staat al op de iPhone.") }
        guard request.contentLength > 4 else { throw HTTPError(411, "Content-Length ontbreekt.") }
        guard Int64(request.contentLength) + 500_000_000 < ModelStore.freeSpace() else {
            throw HTTPError(507, "Te weinig opslagruimte op de iPhone.")
        }

        let temp = ModelStore.path(UUID().uuidString + ".partial")
        guard FileManager.default.createFile(atPath: temp.path, contents: nil) else {
            throw HTTPError(500, "Kan het bestand niet aanmaken.")
        }
        defer { try? FileManager.default.removeItem(at: temp) }
        let handle = try FileHandle(forWritingTo: temp)
        do {
            try await connection.readBody(request) { try handle.write(contentsOf: $0) }
            try handle.close()
        } catch {
            try? handle.close()
            throw error
        }
        guard ModelStore.isGGUF(temp) else { throw HTTPError(400, "Dit is geen GGUF-model.") }
        try FileManager.default.moveItem(at: temp, to: ModelStore.path(name))
        await app.store.refresh()
        try await connection.sendJSON(["ok": true, "model": name])
    }
}
