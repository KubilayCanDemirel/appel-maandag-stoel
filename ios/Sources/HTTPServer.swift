import Foundation
import Network

struct HTTPError: LocalizedError {
    let status: Int
    let message: String
    init(_ status: Int, _ message: String) {
        self.status = status
        self.message = message
    }
    var errorDescription: String? { message }
}

struct HTTPRequest {
    let method: String
    let path: String
    let query: [String: String]
    let headers: [String: String]

    var contentLength: Int { Int(headers["content-length"] ?? "") ?? 0 }
}

/// Eén verzoek per verbinding; daarna wordt de verbinding gesloten.
final class HTTPConnection: @unchecked Sendable {
    private let connection: NWConnection
    private var buffer = Data()
    private(set) var headersSent = false

    init(_ connection: NWConnection) {
        self.connection = connection
    }

    func start(on queue: DispatchQueue) {
        connection.start(queue: queue)
    }

    func cancel() {
        connection.cancel()
    }

    private func receive() async throws -> Data? {
        try await withCheckedThrowingContinuation { cont in
            connection.receive(minimumIncompleteLength: 1, maximumLength: 256 * 1024) { data, _, complete, error in
                if let error {
                    cont.resume(throwing: error)
                } else if let data, !data.isEmpty {
                    cont.resume(returning: data)
                } else {
                    cont.resume(returning: complete ? nil : Data())
                }
            }
        }
    }

    func readRequest() async throws -> HTTPRequest {
        let marker = Data("\r\n\r\n".utf8)
        var headerEnd = buffer.range(of: marker)
        while headerEnd == nil {
            guard buffer.count < 64 * 1024 else { throw HTTPError(431, "Headers te groot.") }
            guard let data = try await receive() else { throw HTTPError(400, "Verbinding verbroken.") }
            buffer.append(data)
            headerEnd = buffer.range(of: marker)
        }
        guard let range = headerEnd else { throw HTTPError(400, "Ongeldig verzoek.") }
        let head = String(decoding: buffer[buffer.startIndex..<range.lowerBound], as: UTF8.self)
        buffer = Data(buffer[range.upperBound...])

        let lines = head.components(separatedBy: "\r\n")
        let parts = lines[0].split(separator: " ")
        guard parts.count == 3, let url = URLComponents(string: String(parts[1])) else {
            throw HTTPError(400, "Ongeldig verzoek.")
        }
        var headers: [String: String] = [:]
        for line in lines.dropFirst() {
            guard let colon = line.firstIndex(of: ":") else { continue }
            headers[line[..<colon].lowercased()] = line[line.index(after: colon)...].trimmingCharacters(in: .whitespaces)
        }
        if headers["transfer-encoding"] != nil {
            throw HTTPError(411, "Content-Length is verplicht.")
        }
        var query: [String: String] = [:]
        for item in url.queryItems ?? [] { query[item.name] = item.value ?? "" }
        return HTTPRequest(method: String(parts[0]), path: url.path, query: query, headers: headers)
    }

    /// Geeft de body in stukken door, zodat grote modellen niet in het geheugen hoeven.
    func readBody(_ request: HTTPRequest, onChunk: (Data) throws -> Void) async throws {
        if request.headers["expect"]?.lowercased() == "100-continue" {
            try await send(Data("HTTP/1.1 100 Continue\r\n\r\n".utf8))
        }
        var remaining = request.contentLength
        guard remaining >= 0 else { throw HTTPError(400, "Ongeldige Content-Length.") }
        while remaining > 0 {
            if buffer.isEmpty {
                guard let data = try await receive() else { throw HTTPError(400, "Upload afgebroken.") }
                buffer = data
                continue
            }
            let count = min(buffer.count, remaining)
            try onChunk(Data(buffer.prefix(count)))
            buffer = Data(buffer.dropFirst(count))
            remaining -= count
        }
    }

    func readJSON(_ request: HTTPRequest) async throws -> [String: Any] {
        guard request.contentLength <= 8 * 1024 * 1024 else { throw HTTPError(413, "Verzoek te groot.") }
        var body = Data()
        try await readBody(request) { body.append($0) }
        guard let object = try? JSONSerialization.jsonObject(with: body) as? [String: Any] else {
            throw HTTPError(400, "Ongeldige JSON.")
        }
        return object
    }

    /// Roept `action` aan zodra de pc de verbinding verbreekt (bijvoorbeeld bij Stop).
    func onDisconnect(_ action: @escaping @Sendable () -> Void) {
        connection.receive(minimumIncompleteLength: 1, maximumLength: 1024) { [weak self] _, _, complete, error in
            if complete || error != nil {
                action()
            } else {
                self?.onDisconnect(action)
            }
        }
    }

    func send(_ data: Data) async throws {
        try await withCheckedThrowingContinuation { (cont: CheckedContinuation<Void, Error>) in
            connection.send(content: data, completion: .contentProcessed { error in
                if let error { cont.resume(throwing: error) } else { cont.resume() }
            })
        }
    }

    func finish() async {
        await withCheckedContinuation { (cont: CheckedContinuation<Void, Never>) in
            connection.send(content: nil, contentContext: .finalMessage, isComplete: true,
                            completion: .contentProcessed { _ in cont.resume() })
        }
        // Geef de laatste bytes tijd om aan te komen voordat de socket verdwijnt.
        try? await Task.sleep(nanoseconds: 300_000_000)
        connection.cancel()
    }

    func sendHeaders(status: Int, type: String, length: Int?) async throws {
        var head = "HTTP/1.1 \(status) \(Self.reason(status))\r\nContent-Type: \(type)\r\n"
        if let length { head += "Content-Length: \(length)\r\n" }
        head += "Cache-Control: no-store\r\nConnection: close\r\n\r\n"
        headersSent = true
        try await send(Data(head.utf8))
    }

    func sendJSON(_ object: Any, status: Int = 200) async throws {
        let body = try JSONSerialization.data(withJSONObject: object)
        try await sendHeaders(status: status, type: "application/json; charset=utf-8", length: body.count)
        try await send(body)
    }

    func sendEvent(_ object: Any) async throws {
        var data = Data("data: ".utf8)
        data.append(try JSONSerialization.data(withJSONObject: object))
        data.append(Data("\n\n".utf8))
        try await send(data)
    }

    private static func reason(_ status: Int) -> String {
        switch status {
        case 200: return "OK"
        case 400: return "Bad Request"
        case 401: return "Unauthorized"
        case 404: return "Not Found"
        case 409: return "Conflict"
        case 411: return "Length Required"
        case 413: return "Payload Too Large"
        case 431: return "Request Header Fields Too Large"
        case 507: return "Insufficient Storage"
        default: return "Internal Server Error"
        }
    }
}

final class HTTPServer: @unchecked Sendable {
    typealias Handler = @Sendable (HTTPConnection) async -> Void

    private let queue = DispatchQueue(label: "http.server", attributes: .concurrent)
    private var listener: NWListener?
    private let handler: Handler
    var onState: (@Sendable (Bool, String?) -> Void)?

    init(handler: @escaping Handler) {
        self.handler = handler
    }

    func start(port: UInt16) {
        stop()
        do {
            let parameters = NWParameters.tcp
            parameters.allowLocalEndpointReuse = true
            let newListener = try NWListener(using: parameters, on: NWEndpoint.Port(rawValue: port)!)
            newListener.stateUpdateHandler = { [weak self, weak newListener] state in
                guard let self, let newListener, self.listener === newListener else { return }
                switch state {
                case .ready: self.onState?(true, nil)
                case .failed(let error): self.onState?(false, error.localizedDescription)
                case .waiting(let error): self.onState?(false, error.localizedDescription)
                default: break
                }
            }
            newListener.newConnectionHandler = { [weak self] connection in
                guard let self else { return }
                let http = HTTPConnection(connection)
                // Per verbinding een eigen seriële queue, zodat de volgorde klopt.
                http.start(on: DispatchQueue(label: "http.connection"))
                let handler = self.handler
                Task.detached { await handler(http) }
            }
            listener = newListener
            newListener.start(queue: queue)
        } catch {
            onState?(false, error.localizedDescription)
        }
    }

    func stop() {
        let old = listener
        listener = nil
        old?.cancel()
        onState?(false, nil)
    }
}
