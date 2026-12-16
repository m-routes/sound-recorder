// SoundRecorder — records whatever audio is playing on this Mac.
// Click Start, click Stop, choose where to save (.m4a).

import SwiftUI
import AppKit
import AVFoundation
import ScreenCaptureKit
import UniformTypeIdentifiers

// MARK: - Recorder

final class Recorder: NSObject, ObservableObject, SCStreamOutput, SCStreamDelegate {
    @Published var isRecording = false
    @Published var elapsed: TimeInterval = 0
    @Published var level: Float = 0          // 0...1 for the meter
    @Published var status = "Ready"

    private var stream: SCStream?
    private var writer: AVAssetWriter?
    private var input: AVAssetWriterInput?
    private var sessionStarted = false
    private var tempURL: URL?
    private var startDate: Date?
    private var timer: Timer?
    private let queue = DispatchQueue(label: "recorder.audio")

    func start() {
        Task { @MainActor in
            do {
                let content = try await SCShareableContent.excludingDesktopWindows(false, onScreenWindowsOnly: true)
                guard let display = content.displays.first else {
                    self.status = "No display found"; return
                }
                let filter = SCContentFilter(display: display, excludingApplications: [], exceptingWindows: [])

                let config = SCStreamConfiguration()
                config.capturesAudio = true
                config.excludesCurrentProcessAudio = true
                config.sampleRate = 48_000
                config.channelCount = 2
                // We only want audio; keep the video side as cheap as possible.
                config.width = 2
                config.height = 2
                config.minimumFrameInterval = CMTime(value: 1, timescale: 1)

                // Prepare the file writer (temp file, moved on save).
                let url = FileManager.default.temporaryDirectory
                    .appendingPathComponent("rec-\(UUID().uuidString).m4a")
                let writer = try AVAssetWriter(outputURL: url, fileType: .m4a)
                let input = AVAssetWriterInput(mediaType: .audio, outputSettings: [
                    AVFormatIDKey: kAudioFormatMPEG4AAC,
                    AVSampleRateKey: 48_000,
                    AVNumberOfChannelsKey: 2,
                    AVEncoderBitRateKey: 256_000,
                ])
                input.expectsMediaDataInRealTime = true
                writer.add(input)
                guard writer.startWriting() else {
                    throw writer.error ?? NSError(domain: "Recorder", code: 1)
                }

                let stream = SCStream(filter: filter, configuration: config, delegate: self)
                try stream.addStreamOutput(self, type: .audio, sampleHandlerQueue: queue)
                try stream.addStreamOutput(self, type: .screen, sampleHandlerQueue: queue)

                queue.sync {
                    self.writer = writer
                    self.input = input
                    self.sessionStarted = false
                }
                self.tempURL = url
                self.stream = stream

                try await stream.startCapture()

                self.isRecording = true
                self.status = "Recording…"
                self.startDate = Date()
                self.elapsed = 0
                self.timer = Timer.scheduledTimer(withTimeInterval: 0.1, repeats: true) { [weak self] _ in
                    guard let self, let s = self.startDate else { return }
                    self.elapsed = Date().timeIntervalSince(s)
                }
            } catch {
                self.status = "Couldn't start: \(error.localizedDescription)\nAllow this app in System Settings › Privacy & Security › Screen & System Audio Recording, then reopen it."
                self.cleanup()
            }
        }
    }

    func stop() {
        Task { @MainActor in
            timer?.invalidate(); timer = nil
            isRecording = false
            level = 0
            status = "Finishing…"
            try? await stream?.stopCapture()
            stream = nil

            let (writer, input, started): (AVAssetWriter?, AVAssetWriterInput?, Bool) = queue.sync {
                let r = (self.writer, self.input, self.sessionStarted)
                self.writer = nil; self.input = nil
                return r
            }
            guard let writer, let input, started, let tempURL else {
                writer?.cancelWriting()
                status = "Nothing was recorded (no sound was playing?)"
                return
            }
            input.markAsFinished()
            await writer.finishWriting()
            if writer.status != .completed {
                status = "Save failed: \(writer.error?.localizedDescription ?? "unknown error")"
                return
            }
            save(tempURL)
        }
    }

    @MainActor private func save(_ tempURL: URL) {
        let df = DateFormatter()
        df.dateFormat = "yyyy-MM-dd 'at' HH.mm.ss"
        let panel = NSSavePanel()
        panel.allowedContentTypes = [UTType.mpeg4Audio]
        panel.nameFieldStringValue = "Recording \(df.string(from: Date())).m4a"
        panel.directoryURL = FileManager.default.urls(for: .musicDirectory, in: .userDomainMask).first
        NSApp.activate(ignoringOtherApps: true)
        if panel.runModal() == .OK, let dest = panel.url {
            do {
                if FileManager.default.fileExists(atPath: dest.path) {
                    try FileManager.default.removeItem(at: dest)
                }
                try FileManager.default.moveItem(at: tempURL, to: dest)
                status = "Saved to \(dest.lastPathComponent)"
                NSWorkspace.shared.activateFileViewerSelecting([dest])
            } catch {
                status = "Save failed: \(error.localizedDescription)"
            }
        } else {
            try? FileManager.default.removeItem(at: tempURL)
            status = "Recording discarded"
        }
    }

    @MainActor private func cleanup() {
        timer?.invalidate(); timer = nil
        isRecording = false
        stream = nil
        queue.sync { writer?.cancelWriting(); writer = nil; input = nil }
    }

    // MARK: SCStreamOutput (runs on `queue`)

    func stream(_ stream: SCStream, didOutputSampleBuffer sb: CMSampleBuffer, of type: SCStreamOutputType) {
        guard type == .audio, sb.isValid, let writer, let input else { return }
        if !sessionStarted {
            writer.startSession(atSourceTime: sb.presentationTimeStamp)
            sessionStarted = true
        }
        if input.isReadyForMoreMediaData {
            input.append(sb)
        }
        updateLevel(sb)
    }

    func stream(_ stream: SCStream, didStopWithError error: Error) {
        DispatchQueue.main.async {
            self.status = "Stopped: \(error.localizedDescription)"
            self.cleanup()
        }
    }

    private func updateLevel(_ sb: CMSampleBuffer) {
        var peak: Float = 0
        try? sb.withAudioBufferList { abl, _ in
            for buf in abl {
                guard let p = buf.mData?.assumingMemoryBound(to: Float.self) else { continue }
                let n = Int(buf.mDataByteSize) / MemoryLayout<Float>.size
                for i in 0..<n { peak = max(peak, abs(p[i])) }
            }
        }
        DispatchQueue.main.async { self.level = min(1, peak) }
    }
}

// MARK: - UI

struct ContentView: View {
    @StateObject private var rec = Recorder()

    var body: some View {
        VStack(spacing: 16) {
            Text(timeString(rec.elapsed))
                .font(.system(size: 40, weight: .light, design: .monospaced))
                .foregroundStyle(rec.isRecording ? .primary : .secondary)

            GeometryReader { g in
                ZStack(alignment: .leading) {
                    Capsule().fill(Color.secondary.opacity(0.2))
                    Capsule().fill(Color.green)
                        .frame(width: g.size.width * CGFloat(rec.level))
                        .animation(.linear(duration: 0.08), value: rec.level)
                }
            }
            .frame(height: 6)

            Button {
                rec.isRecording ? rec.stop() : rec.start()
            } label: {
                Label(rec.isRecording ? "Stop & Save" : "Start Recording",
                      systemImage: rec.isRecording ? "stop.fill" : "record.circle")
                    .frame(maxWidth: .infinity)
            }
            .controlSize(.large)
            .buttonStyle(.borderedProminent)
            .tint(rec.isRecording ? .red : .accentColor)
            .keyboardShortcut(.space, modifiers: [])

            Text(rec.status)
                .font(.callout)
                .foregroundStyle(.secondary)
                .multilineTextAlignment(.center)
                .fixedSize(horizontal: false, vertical: true)
        }
        .padding(24)
        .frame(width: 320)
    }

    private func timeString(_ t: TimeInterval) -> String {
        let s = Int(t)
        return String(format: "%02d:%02d:%02d", s / 3600, (s / 60) % 60, s % 60)
    }
}

@main
struct SoundRecorderApp: App {
    var body: some Scene {
        WindowGroup("Sound Recorder") { ContentView() }
            .windowResizability(.contentSize)
    }
}
