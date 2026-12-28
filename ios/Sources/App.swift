import SwiftUI

@main
struct IPhoneAIApp: App {
    @StateObject private var app = AppModel()
    @Environment(\.scenePhase) private var phase

    var body: some Scene {
        WindowGroup {
            ContentView(app: app, store: app.store)
                .onChange(of: phase, initial: true) { _, newPhase in
                    switch newPhase {
                    case .active: app.becameActive()
                    case .background: app.enteredBackground()
                    default: break
                    }
                }
        }
    }
}

struct ContentView: View {
    @ObservedObject var app: AppModel
    @ObservedObject var store: ModelStore
    @State private var customURL = ""
    @State private var toDelete: LocalModel?

    var body: some View {
        NavigationStack {
            List {
                connection
                models
                downloads
                settings
            }
            .navigationTitle("iPhone AI")
            .refreshable { store.refresh() }
            .alert("Er ging iets mis", isPresented: Binding(get: { app.errorMessage != nil }, set: { if !$0 { app.errorMessage = nil } })) {
                Button("OK", role: .cancel) {}
            } message: {
                Text(app.errorMessage ?? "")
            }
            .confirmationDialog("Model verwijderen?", isPresented: Binding(get: { toDelete != nil }, set: { if !$0 { toDelete = nil } }),
                                titleVisibility: .visible, presenting: toDelete) { model in
                Button("Verwijder \(model.name)", role: .destructive) {
                    app.perform { try await app.deleteModel(model.name) }
                }
            }
        }
    }

    private var connection: some View {
        Section {
            Label(app.isListening ? "Klaar voor je pc" : (app.serverError ?? "Server start…"),
                  systemImage: app.isListening ? "checkmark.circle.fill" : "exclamationmark.circle")
                .foregroundStyle(app.isListening ? .green : .orange)
            ForEach(app.addresses, id: \.self) { address in
                LabeledContent("Wifi-adres", value: address).textSelection(.enabled)
            }
            LabeledContent("Toegangscode") {
                Text(app.token).font(.title3.monospaced().bold()).textSelection(.enabled)
            }
            if app.activeRequests > 0 {
                HStack {
                    ProgressView()
                    Text("Bezig met antwoorden").padding(.leading, 6)
                }
            } else if let stats = app.lastStats {
                LabeledContent("Laatste antwoord", value: String(format: "%.1f tokens/s", stats.tokensPerSecond))
            }
        } header: {
            Text("Verbinding")
        } footer: {
            Text("Houd deze app open op het scherm. Via USB heb je alleen de toegangscode nodig.")
        }
    }

    private var models: some View {
        Section("Modellen op deze iPhone") {
            if store.models.isEmpty {
                Text("Nog geen modellen. Download er hieronder een of stuur er een vanaf je pc.").foregroundStyle(.secondary)
            }
            ForEach(store.models) { model in
                Button {
                    app.perform {
                        if app.loadedModel == model.name { await app.unloadModel() } else { try await app.loadModel(model.name) }
                    }
                } label: {
                    HStack {
                        VStack(alignment: .leading) {
                            Text(model.name).foregroundStyle(.primary)
                            Text(ByteCountFormatter.string(fromByteCount: model.size, countStyle: .file))
                                .font(.caption).foregroundStyle(.secondary)
                        }
                        Spacer()
                        if app.loadingModel == model.name {
                            ProgressView()
                        } else if app.loadedModel == model.name {
                            Text("Geladen").font(.caption.bold()).foregroundStyle(.green)
                        } else {
                            Text("Laad").font(.caption)
                        }
                    }
                }
                .disabled(app.loadingModel != nil)
                .swipeActions {
                    Button("Verwijder") { toDelete = model }.tint(.red)
                }
            }
        }
    }

    private var downloads: some View {
        Section("Model downloaden") {
            if let name = store.downloadName {
                VStack(alignment: .leading) {
                    Text(name).font(.caption)
                    ProgressView(value: store.downloadProgress)
                    Button("Stop download", role: .destructive) { store.cancelDownload() }.font(.caption)
                }
            }
            if let error = store.downloadError {
                Text(error).foregroundStyle(.red)
            }
            ForEach(SuggestedModel.all.filter { !store.contains($0.fileName) }) { model in
                Button {
                    app.perform { try store.download(model.url) }
                } label: {
                    HStack {
                        VStack(alignment: .leading) {
                            Text(model.title).foregroundStyle(.primary)
                            Text(model.note).font(.caption).foregroundStyle(.secondary)
                        }
                        Spacer()
                        Image(systemName: "arrow.down.circle")
                    }
                }
                .disabled(store.downloadName != nil)
            }
            TextField("https://… .gguf", text: $customURL)
                .textInputAutocapitalization(.never)
                .autocorrectionDisabled()
                .keyboardType(.URL)
                .onSubmit {
                    app.perform {
                        try store.download(customURL.trimmingCharacters(in: .whitespaces))
                        customURL = ""
                    }
                }
        }
    }

    private var settings: some View {
        Section {
            Picker("Context", selection: $app.contextSize) {
                ForEach([2048, 4096, 8192], id: \.self) { Text("\($0) tokens").tag($0) }
            }
            Button("Nieuwe toegangscode") { app.renewToken() }
        } header: {
            Text("Instellingen")
        } footer: {
            Text("Een grotere context onthoudt meer, maar kost geheugen. Dit geldt bij het volgende laden van een model.")
        }
    }
}
