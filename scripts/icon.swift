import AppKit
// Draws the app icon: an arrow lifting off a base line.
let dir = CommandLine.arguments[1]
for (px, name) in [(16,"16x16"),(32,"16x16@2x"),(32,"32x32"),(64,"32x32@2x"),(128,"128x128"),(256,"128x128@2x"),(256,"256x256"),(512,"256x256@2x"),(512,"512x512"),(1024,"512x512@2x")] {
    let rep = NSBitmapImageRep(bitmapDataPlanes: nil, pixelsWide: px, pixelsHigh: px, bitsPerSample: 8, samplesPerPixel: 4, hasAlpha: true, isPlanar: false, colorSpaceName: .deviceRGB, bytesPerRow: 0, bitsPerPixel: 0)!
    NSGraphicsContext.current = NSGraphicsContext(bitmapImageRep: rep)
    let c = NSGraphicsContext.current!.cgContext; c.scaleBy(x: CGFloat(px)/1024, y: CGFloat(px)/1024)
    NSColor(srgbRed: 0.08, green: 0.08, blue: 0.08, alpha: 1).setFill()
    NSBezierPath(roundedRect: NSRect(x: 100, y: 100, width: 824, height: 824), xRadius: 186, yRadius: 186).fill()
    NSColor(srgbRed: 0.96, green: 0.72, blue: 0.18, alpha: 1).setFill()
    let a = NSBezierPath()   // an arrow going up
    for (i, p) in [(512, 760), (700, 560), (578, 560), (578, 400), (446, 400), (446, 560), (324, 560)].enumerated() { let q = NSPoint(x: p.0, y: p.1); if i == 0 { a.move(to: q) } else { a.line(to: q) } }
    a.close(); a.fill()
    NSColor(srgbRed: 0.91, green: 0.91, blue: 0.91, alpha: 1).setFill()
    NSBezierPath(rect: NSRect(x: 300, y: 268, width: 424, height: 72)).fill()
    try! rep.representation(using: .png, properties: [:])!.write(to: URL(fileURLWithPath: "\(dir)/icon_\(name).png"))
}
