import Foundation

struct LocalModel: Identifiable, Equatable {
    let name: String
    let size: Int64
    var id: String { name }
}

struct SuggestedModel: Identifiable {
    let title: String
    let note: String
    let url: String
    var id: String { url }
    var fileName: String { URL(string: url)?.lastPathComponent ?? title }

    // Deze modellen gebruiken een chatopmaak die llama.cpp ingebouwd kent.
    static let all: [SuggestedModel] = [
        .init(title: "Llama 3.2 1B", note: "0,8 GB · snelst",
              url: "https://huggingface.co/bartowski/Llama-3.2-1B-Instruct-GGUF/resolve/main/Llama-3.2-1B-Instruct-Q4_K_M.gguf"),
        .init(title: "Qwen 2.5 1.5B", note: "1,1 GB · snel, veel talen",
              url: "https://huggingface.co/Qwen/Qwen2.5-1.5B-Instruct-GGUF/resolve/main/qwen2.5-1.5b-instruct-q4_k_m.gguf"),
        .init(title: "Qwen 2.5 Coder 3B", note: "1,9 GB · programmeren",
              url: "https://huggingface.co/bartowski/Qwen2.5-Coder-3B-Instruct-GGUF/resolve/main/Qwen2.5-Coder-3B-Instruct-Q4_K_M.gguf"),
        .init(title: "Llama 3.2 3B", note: "2,0 GB · goede allrounder",
              url: "https://huggingface.co/bartowski/Llama-3.2-3B-Instruct-GGUF/resolve/main/Llama-3.2-3B-Instruct-Q4_K_M.gguf"),
        .init(title: "Gemma 3 4B", note: "2,5 GB · beste kwaliteit, krap in geheugen",
              url: "https://huggingface.co/ggml-org/gemma-3-4b-it-GGUF/resolve/main/gemma-3-4b-it-Q4_K_M.gguf"),
    ]
}

@MainActor
final class ModelStore: NSObject, ObservableObject {
    @Published private(set) var models: [LocalModel] = []
    @Published private(set) var downloadName: String?
    @Published private(set) var downloadProgress = 0.0
    @Published private(set) var downloadError: String?

    nonisolated static let directory: URL = {
        let base = FileManager.default.urls(for: .documentDirectory, in: .userDomainMask)[0]
        var dir = base.appendingPathComponent("Models", isDirectory: true)
        try? FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
        var values = URLResourceValues()
        values.isExcludedFromBackup = true
        try? dir.setResourceValues(values)
        return dir
    }()

    private var task: URLSessionDownloadTask?
    private lazy var session = URLSession(configuration: .default, delegate: self, delegateQueue: nil)

    override init() {
        super.init()
        // Resten van afgebroken uploads opruimen.
        let files = (try? FileManager.default.contentsOfDirectory(at: Self.directory, includingPropertiesForKeys: nil)) ?? []
        for file in files where file.pathExtension == "partial" { try? FileManager.default.removeItem(at: file) }
        refresh()
    }

    func refresh() {
        let files = (try? FileManager.default.contentsOfDirectory(at: Self.directory, includingPropertiesForKeys: [.fileSizeKey])) ?? []
        models = files
            .filter { $0.pathExtension.lowercased() == "gguf" }
            .map { LocalModel(name: $0.lastPathComponent,
                              size: Int64((try? $0.resourceValues(forKeys: [.fileSizeKey]).fileSize) ?? 0)) }
            .sorted { $0.name.localizedCaseInsensitiveCompare($1.name) == .orderedAscending }
    }

    func contains(_ name: String) -> Bool { models.contains { $0.name == name } }

    func delete(_ name: String) throws {
        guard contains(name) else { throw HTTPError(404, "Model '\(name)' staat niet op de iPhone.") }
        try FileManager.default.removeItem(at: Self.path(name))
        refresh()
    }

    func download(_ address: String) throws {
        guard downloadName == nil else { throw HTTPError(409, "Er loopt al een download.") }
        guard let url = URL(string: address), url.scheme == "https", let name = Self.safeName(url.lastPathComponent) else {
            throw HTTPError(400, "Geef een https-link naar een .gguf-bestand.")
        }
        guard !contains(name) else { throw HTTPError(409, "'\(name)' staat al op de iPhone.") }
        downloadError = nil
        downloadProgress = 0
        downloadName = name
        let newTask = session.downloadTask(with: url)
        newTask.taskDescription = name
        task = newTask
        newTask.resume()
    }

    func cancelDownload() {
        task?.cancel()
    }

    fileprivate func finishDownload(error: String?) {
        downloadError = error
        downloadName = nil
        downloadProgress = 0
        task = nil
        refresh()
    }

    nonisolated static func path(_ name: String) -> URL { directory.appendingPathComponent(name) }

    /// Voorkomt dat een bestandsnaam buiten de modellenmap kan wijzen.
    nonisolated static func safeName(_ raw: String) -> String? {
        let name = (raw as NSString).lastPathComponent
        let allowed = CharacterSet(charactersIn: "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789._-")
        guard name.count > 5, name.count < 150, !name.hasPrefix("."),
              name.lowercased().hasSuffix(".gguf"),
              name.unicodeScalars.allSatisfy({ allowed.contains($0) }) else { return nil }
        return name
    }

    nonisolated static func isGGUF(_ url: URL) -> Bool {
        guard let handle = try? FileHandle(forReadingFrom: url) else { return false }
        defer { try? handle.close() }
        return (try? handle.read(upToCount: 4)) == Data("GGUF".utf8)
    }

    nonisolated static func freeSpace() -> Int64 {
        let values = try? directory.resourceValues(forKeys: [.volumeAvailableCapacityForImportantUsageKey])
        return values?.volumeAvailableCapacityForImportantUsage ?? 0
    }
}

extension ModelStore: URLSessionDownloadDelegate {
    nonisolated func urlSession(_ session: URLSession, downloadTask: URLSessionDownloadTask, didWriteData bytesWritten: Int64,
                                totalBytesWritten: Int64, totalBytesExpectedToWrite: Int64) {
        guard totalBytesExpectedToWrite > 0 else { return }
        let progress = Double(totalBytesWritten) / Double(totalBytesExpectedToWrite)
        Task { @MainActor in
            // Niet bij elk pakketje het scherm verversen.
            if progress - self.downloadProgress > 0.002 { self.downloadProgress = progress }
        }
    }

    nonisolated func urlSession(_ session: URLSession, downloadTask: URLSessionDownloadTask, didFinishDownloadingTo location: URL) {
        // Het tijdelijke bestand verdwijnt na deze functie, dus direct verplaatsen.
        var failure: String?
        let status = (downloadTask.response as? HTTPURLResponse)?.statusCode ?? 0
        if status != 200 {
            failure = "Download mislukt (HTTP \(status))."
        } else if !Self.isGGUF(location) {
            failure = "Het gedownloade bestand is geen GGUF-model."
        } else if let name = downloadTask.taskDescription {
            do {
                try FileManager.default.moveItem(at: location, to: Self.path(name))
            } catch {
                failure = error.localizedDescription
            }
        }
        Task { @MainActor in self.finishDownload(error: failure) }
    }

    nonisolated func urlSession(_ session: URLSession, task: URLSessionTask, didCompleteWithError error: Error?) {
        guard let error else { return }
        let cancelled = (error as NSError).code == NSURLErrorCancelled
        let message = cancelled ? nil : error.localizedDescription
        Task { @MainActor in self.finishDownload(error: message) }
    }
}
