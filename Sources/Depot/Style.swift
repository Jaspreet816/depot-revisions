import CryptoKit
import DepotCore
import QuickLookThumbnailing
import SwiftUI
import UniformTypeIdentifiers

extension Color {
    init(_ v: Int) { self.init(.sRGB, red: Double(v >> 16 & 255) / 255, green: Double(v >> 8 & 255) / 255, blue: Double(v & 255) / 255) }
}
/// Neutral greys so renders are judged in true colour, and one accent for "do this" and "this is on".
enum Ink {
    static let bg = Color(0x141414), side = Color(0x0E0E0E), panel = Color(0x1A1A1A), raised = Color(0x262626), field = Color(0x0E0E0E)
    static let text = Color(0xE8E8E8), dim = Color(0x9C9C9C), line = Color(0x2A2A2A), edge = Color(0x4A4A4A), guide = Color(0x565656)
    static let accent = Color(0xF5B82E), onAccent = Color(0x171304)
}
extension Ink { static let moved = Color(0xB9A3F0) }
extension ChangeKind {
    var title: String { rawValue.capitalized }
    var symbol: String { switch self { case .added: "plus"; case .updated: "pencil"; case .deleted: "minus" } }
    var color: Color { switch self { case .added: Color(0x62C67A); case .updated: Color(0x7AAEFF); case .deleted: Color(0xFF7A6E) } }
}
func bytes(_ n: Int64) -> String { ByteCountFormatter.string(fromByteCount: n, countStyle: .file) }
func fileCount(_ n: Int) -> String { n == 1 ? "1 file" : "\(n) files" }
func day(_ d: Date) -> String {
    Calendar.current.isDateInToday(d) ? "Today, " + d.formatted(date: .omitted, time: .shortened) : d.formatted(.dateTime.day().month(.abbreviated).year())
}
struct Rule: View { var body: some View { Rectangle().fill(Ink.line).frame(height: 1) } }

/// `main` is the one action a screen is for.
struct FlatButton: ButtonStyle {
    var main = false, wide = false
    @Environment(\.isEnabled) private var enabled
    @State private var over = false
    func makeBody(configuration c: Configuration) -> some View {
        c.label.font(.system(size: 13, weight: main ? .semibold : .medium)).lineLimit(1)
            .foregroundStyle(main ? Ink.onAccent : Ink.text)
            .padding(.horizontal, 14).frame(maxWidth: wide ? .infinity : nil).frame(height: 30)
            .background(main ? Ink.accent : Ink.raised, in: RoundedRectangle(cornerRadius: 5))
            .overlay(RoundedRectangle(cornerRadius: 5).fill(.white.opacity(c.isPressed ? 0 : over && enabled ? 0.1 : 0)).allowsHitTesting(false))
            .opacity(enabled ? (c.isPressed ? 0.8 : 1) : 0.4).contentShape(Rectangle()).onHover { over = $0 }
    }
}
struct IconButton: View {
    var title: String, symbol: String, act: () -> Void
    @State private var over = false
    var body: some View {
        Button(action: act) {
            Image(systemName: symbol).font(.system(size: 13)).foregroundStyle(over ? Ink.text : Ink.dim).frame(width: 28, height: 28)
                .background(over ? Ink.raised : .clear, in: RoundedRectangle(cornerRadius: 5)).contentShape(Rectangle())
        }.buttonStyle(.plain).onHover { over = $0 }.help(title).accessibilityLabel(title)
    }
}
struct Tick: ToggleStyle {
    var mixed = false
    func makeBody(configuration c: Configuration) -> some View {
        Button { c.isOn.toggle() } label: {
            ZStack {
                RoundedRectangle(cornerRadius: 3).fill(c.isOn || mixed ? Ink.accent : .clear)
                RoundedRectangle(cornerRadius: 3).strokeBorder(c.isOn || mixed ? Ink.accent : Color(0x6E6E6E), lineWidth: 1)
                if c.isOn || mixed { Image(systemName: c.isOn ? "checkmark" : "minus").font(.system(size: 9, weight: .heavy)).foregroundStyle(Ink.onAccent) }
            }.frame(width: 15, height: 15).padding(5).contentShape(Rectangle())
        }.buttonStyle(.plain).accessibilityRepresentation { Toggle(isOn: c.$isOn) { c.label } }
    }
}

// MARK: Pictures

/// Previews of files, plus small saved copies so History can show what an old version looked like.
enum Pictures {
    static func isVisual(_ path: String) -> Bool {
        guard let t = UTType(filenameExtension: (path as NSString).pathExtension) else { return true }
        return !t.conforms(to: .text) && !t.conforms(to: .archive)
    }
    static func isImage(_ path: String) -> Bool { UTType(filenameExtension: (path as NSString).pathExtension)?.conforms(to: .image) == true }

    static func make(_ url: URL, _ size: CGFloat) async -> CGImage? {
        guard isVisual(url.path) else { return nil }
        let r = QLThumbnailGenerator.Request(fileAt: url, size: CGSize(width: size, height: size), scale: 2, representationTypes: .thumbnail)
        guard let cg = try? await QLThumbnailGenerator.shared.generateBestRepresentation(for: r).cgImage, !isBlank(cg) else { return nil }
        return cg
    }
    /// Some 3D files hand back an almost empty picture instead of none.
    private static func isBlank(_ image: CGImage) -> Bool {
        var px = [UInt8](repeating: 0, count: 16 * 16 * 4)
        guard let c = CGContext(data: &px, width: 16, height: 16, bitsPerComponent: 8, bytesPerRow: 64, space: CGColorSpaceCreateDeviceRGB(),
                                bitmapInfo: CGImageAlphaInfo.premultipliedLast.rawValue) else { return false }
        c.draw(image, in: CGRect(x: 0, y: 0, width: 16, height: 16))
        return stride(from: 3, to: px.count, by: 4).reduce(0) { $0 + Int(px[$1]) } < 256 * 40
    }
    static func saved(_ folder: URL, _ path: String, _ rev: Int) -> URL {
        let h = SHA256.hash(data: Data(path.utf8)).prefix(12).map { String(format: "%02x", $0) }.joined()
        return folder.appendingPathComponent("\(h)-\(rev).jpg")
    }
    static func save(_ files: [SubmittedFile], source: String, to folder: URL) async {
        try? FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        for f in files.prefix(200) where f.kind != .deleted {
            guard let cg = await make(URL(fileURLWithPath: source).appendingPathComponent(f.path), 320) else { continue }
            try? NSBitmapImageRep(cgImage: cg).representation(using: .jpeg, properties: [.compressionFactor: 0.8])?.write(to: saved(folder, f.path, f.rev))
        }
    }
}

/// A file's real preview, or the Mac's own icon for its type.
struct Preview: View {
    var name: String
    var file: URL?
    var saved: URL?
    var size: CGSize
    /// Changes when the file does, so the picture is made again.
    var stamp = ""
    @State private var image: CGImage?
    private var big: Bool { size.width > 100 }
    var body: some View {
        ZStack {
            if big { Ink.side }
            if let image { Image(decorative: image, scale: 2).resizable().aspectRatio(contentMode: big ? .fit : .fill) }
            else {
                Image(nsImage: NSWorkspace.shared.icon(for: UTType(filenameExtension: (name as NSString).pathExtension) ?? .data))
                    .resizable().aspectRatio(contentMode: .fit).frame(width: big ? 72 : size.height, height: big ? 72 : size.height)
            }
        }
        .frame(width: size.width, height: size.height).clipShape(RoundedRectangle(cornerRadius: big ? 0 : 2)).accessibilityHidden(true)
        .task(id: "\(file?.path ?? "")|\(saved?.path ?? "")|\(stamp)") {
            if let file, let i = await Pictures.make(file, max(size.width, size.height)) { image = i; return }
            image = saved.flatMap { NSImage(contentsOf: $0)?.cgImage(forProposedRect: nil, context: nil, hints: nil) }
        }
    }
}
