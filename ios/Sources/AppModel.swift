import Foundation
import UIKit

@MainActor
final class AppModel: ObservableObject {
    static let port: UInt16 = 8080

    @Published private(set) var token: String
    @Published private(set) var isListening = false
    @Published private(set) var serverError: String?
    @Published private(set) var addresses: [String] = []
    @Published private(set) var loadedModel: String?
    @Published private(set) var loadingModel: String?
    @Published private(set) var activeRequests = 0
    @Published private(set) var lastStats: GenerationStats?
    @Published var errorMessage: String?
    @Published var contextSize: Int {
        didSet { UserDefaults.standard.set(contextSize, forKey: "contextSize") }
    }

    let store = ModelStore()
    let engine = LlamaEngine()
    private var server: HTTPServer?

    init() {
        let defaults = UserDefaults.standard
        let saved = defaults.integer(forKey: "contextSize")
        contextSize = saved > 0 ? saved : 4096

        var code = defaults.string(forKey: "token") ?? ""
        if code.isEmpty {
            code = Self.newCode()
            defaults.set(code, forKey: "token")
        }
        #if targetEnvironment(simulator)
        // Alleen voor de automatische test in de simulator.
        if let test = ProcessInfo.processInfo.environment["IPHONE_AI_TOKEN"] { code = test }
        #endif
        token = code

        UIDevice.current.isBatteryMonitoringEnabled = true
        let api = API(app: self, engine: engine)
        let server = HTTPServer { await api.handle($0) }
        server.onState = { [weak self] ready, error in
            Task { @MainActor in
                self?.isListening = ready
                self?.serverError = error
            }
        }
        self.server = server
    }

    // MARK: - Server

    func becameActive() {
        // iOS sluit de poort als de app gepauzeerd is geweest, dus altijd opnieuw openen.
        UIApplication.shared.isIdleTimerDisabled = true
        addresses = Self.localAddresses()
        store.refresh()
        server?.start(port: Self.port)
    }

    func enteredBackground() {
        // De GPU mag op de achtergrond niet gebruikt worden.
        UIApplication.shared.isIdleTimerDisabled = false
        engine.cancelCurrent()
        server?.stop()
    }

    func renewToken() {
        token = Self.newCode()
        UserDefaults.standard.set(token, forKey: "token")
    }

    func requestStarted() { activeRequests += 1 }

    func requestFinished(_ stats: GenerationStats?) {
        activeRequests = max(0, activeRequests - 1)
        if let stats { lastStats = stats }
    }

    // MARK: - Modellen

    func loadModel(_ name: String) async throws {
        store.refresh()
        guard store.contains(name) else { throw HTTPError(404, "Model '\(name)' staat niet op de iPhone.") }
        if engine.loadedModel == name { return }
        loadingModel = name
        defer {
            loadingModel = nil
            loadedModel = engine.loadedModel
        }
        try await engine.load(path: ModelStore.path(name).path, name: name, contextSize: contextSize)
        UserDefaults.standard.set(name, forKey: "lastModel")
    }

    func unloadModel() async {
        await engine.unload()
        loadedModel = engine.loadedModel
    }

    func deleteModel(_ name: String) async throws {
        if engine.loadedModel == name { await unloadModel() }
        try store.delete(name)
    }

    /// Kiest het gevraagde model, of anders het geladen, laatst gebruikte of eerste model.
    func ensureModel(_ requested: String) async throws -> String {
        var name = requested
        if name.isEmpty || name == "default" {
            store.refresh()
            let last = UserDefaults.standard.string(forKey: "lastModel") ?? ""
            name = engine.loadedModel ?? (store.contains(last) ? last : store.models.first?.name ?? "")
        }
        guard !name.isEmpty else { throw HTTPError(409, "Er staat nog geen model op de iPhone.") }
        try await loadModel(name)
        return name
    }

    /// Voor knoppen in het scherm: toont fouten in plaats van ze door te geven.
    func perform(_ action: @escaping () async throws -> Void) {
        Task {
            do { try await action() } catch { errorMessage = error.localizedDescription }
        }
    }

    // MARK: - Hulp

    private static func newCode() -> String {
        // Zonder tekens die op elkaar lijken (0/O, 1/I/L).
        let letters = Array("ABCDEFGHJKMNPQRSTUVWXYZ23456789")
        var generator = SystemRandomNumberGenerator()
        return String((0..<10).map { _ in letters.randomElement(using: &generator)! })
    }

    private static func localAddresses() -> [String] {
        var result: [String] = []
        var first: UnsafeMutablePointer<ifaddrs>?
        guard getifaddrs(&first) == 0 else { return [] }
        defer { freeifaddrs(first) }
        var cursor = first
        while let current = cursor {
            defer { cursor = current.pointee.ifa_next }
            guard let address = current.pointee.ifa_addr, address.pointee.sa_family == UInt8(AF_INET) else { continue }
            let name = String(cString: current.pointee.ifa_name)
            // en = wifi, bridge = persoonlijke hotspot
            guard name.hasPrefix("en") || name.hasPrefix("bridge") else { continue }
            var host = [CChar](repeating: 0, count: Int(NI_MAXHOST))
            if getnameinfo(address, socklen_t(address.pointee.sa_len), &host, socklen_t(host.count), nil, 0, NI_NUMERICHOST) == 0 {
                let text = String(cString: host)
                if !text.hasPrefix("169.254.") { result.append(text) }
            }
        }
        return result
    }
}
