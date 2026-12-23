// Elio's helper on a Mac: sends the screen as H.264 and plays back the mouse and keyboard it is told of.
//
// It listens on this Mac alone (127.0.0.1), so the only way in from outside is a tunnel through SSH, and it asks
// for the token Elio wrote into a file only this account can read. It quits when that one client leaves.
//
// Every message, both ways: a length (4 bytes, big-endian, counting what follows), a type (1 byte), the body.
//   to Elio:   1 size (width u16, height u16) · 2 frame (time µs u64, key u8, Annex B) · 3 allowed (screen u8,
//              input u8) · 4 pong (u64) · 5 error (text) · 10 copied on the Mac (text)
//   from Elio: 1 token · 2 move (x u16, y u16) · 3 button (which u8, down u8, x u16, y u16) · 4 wheel (dx i16,
//              dy i16) · 5 key (code u16, down u8) · 6 text · 7 ping (u64) · 8 send a key frame · 9 a frame came
//              · 10 copied there (text)

import AppKit
import ApplicationServices
import CoreGraphics
import CoreMedia
import Foundation
import Network
import ScreenCaptureKit
import VideoToolbox

setvbuf(stdout, nil, _IOLBF, 0)

func option(_ name: String) -> String? {
    let all = CommandLine.arguments
    guard let at = all.firstIndex(of: name), at + 1 < all.count else { return nil }
    return all[at + 1]
}

func quit(_ why: String) -> Never {
    print("quit: \(why)")
    exit(0)
}

extension Data {
    mutating func append<T: FixedWidthInteger>(big value: T) {
        Swift.withUnsafeBytes(of: value.bigEndian) { append(contentsOf: $0) }
    }
    func number<T: FixedWidthInteger>(_ type: T.Type, at offset: Int) -> T {
        var value: T = 0
        for index in 0..<MemoryLayout<T>.size { value = (value << 8) | T(truncatingIfNeeded: self[startIndex + offset + index]) }
        return value
    }
}

// MARK: - The one client

final class Link {
    private let connection: NWConnection
    private let queue: DispatchQueue
    private(set) var authorised = false
    var message: ((UInt8, Data) -> Void)?
    var welcomed: (() -> Void)?

    init(_ connection: NWConnection, _ queue: DispatchQueue) {
        self.connection = connection
        self.queue = queue
    }

    func start(token: Data) {
        connection.stateUpdateHandler = { state in
            if case .failed = state { quit("the connection failed") }
        }
        connection.start(queue: queue)
        read(token)
    }

    private func read(_ token: Data) {
        connection.receive(minimumIncompleteLength: 4, maximumLength: 4) { header, _, _, _ in
            guard let header, header.count == 4 else { quit("the client left") }
            let length = Int(header.number(UInt32.self, at: 0))
            // Nothing Elio says is long, and a stranger gets to say very little.
            guard length >= 1, length <= (self.authorised ? 1 << 20 : 256) else { quit("a message of a strange length") }
            self.connection.receive(minimumIncompleteLength: length, maximumLength: length) { body, _, _, _ in
                guard let body, body.count == length else { quit("the client left") }
                let type = body[body.startIndex]
                let rest = Data(body.dropFirst())
                if self.authorised {
                    self.message?(type, rest)
                } else {
                    var difference = UInt8(rest.count == token.count ? 0 : 1)
                    for (a, b) in zip(rest, token) { difference |= a ^ b }
                    guard type == 1, difference == 0 else { quit("a wrong token") }
                    self.authorised = true
                    self.welcomed?()
                }
                self.read(token)
            }
        }
    }

    func send(_ type: UInt8, _ body: Data) {
        guard authorised else { return }
        var packet = Data(capacity: body.count + 5)
        packet.append(big: UInt32(body.count + 1))
        packet.append(type)
        packet.append(body)
        connection.send(content: packet, completion: .contentProcessed { error in
            if error != nil { quit("sending failed") }
        })
    }
}

// MARK: - The screen

final class Screen: NSObject, SCStreamOutput, SCStreamDelegate {
    private let queue: DispatchQueue
    private let link: Link
    private var stream: SCStream?
    private var encoder: VTCompressionSession?
    private var latest: CVPixelBuffer?
    private var latestTime = CMTime.zero
    private var owed = false
    private var keyWanted = true

    // Frames on their way, by when they set off. What Elio has not said it got counts, so that nothing piles up
    // in SSH's buffers or the network's: an old picture is of no use to anybody.
    private var onTheWay: [DispatchTime] = []
    private let mostOnTheWay = 4
    private var slowest = 0.0
    private var mostBits = 0
    private var bits = 0
    private var lateFor = 0

    // A picture encoded in a hurry is soft, and a still screen sends nothing that would sharpen it. So the last one
    // is sent a few times more once nothing has changed for a moment.
    private var changed = DispatchTime.now()
    private var sharpened = 0
    private(set) var width = 0
    private(set) var height = 0

    init(_ link: Link, _ queue: DispatchQueue) {
        self.link = link
        self.queue = queue
    }

    func start(maxWidth: Int, fps: Int, bitrate: Int) async throws {
        let content = try await SCShareableContent.excludingDesktopWindows(false, onScreenWindowsOnly: true)
        guard let display = content.displays.first(where: { $0.displayID == CGMainDisplayID() }) ?? content.displays.first else {
            throw NSError(domain: "Elio", code: 1, userInfo: [NSLocalizedDescriptionKey: "This Mac has no display."])
        }

        let mode = CGDisplayCopyDisplayMode(display.displayID)
        let pixelWidth = mode?.pixelWidth ?? display.width
        let pixelHeight = mode?.pixelHeight ?? display.height
        let scale = min(1.0, Double(maxWidth) / Double(pixelWidth))
        let size = (Int(Double(pixelWidth) * scale) & ~1, Int(Double(pixelHeight) * scale) & ~1)

        var made: VTCompressionSession?
        let wish = [kVTVideoEncoderSpecification_EnableLowLatencyRateControl: true] as CFDictionary
        let status = VTCompressionSessionCreate(allocator: nil, width: Int32(size.0), height: Int32(size.1), codecType: kCMVideoCodecType_H264,
            encoderSpecification: wish, imageBufferAttributes: nil, compressedDataAllocator: nil, outputCallback: nil, refcon: nil, compressionSessionOut: &made)
        guard status == noErr, let session = made else {
            throw NSError(domain: "Elio", code: Int(status), userInfo: [NSLocalizedDescriptionKey: "The video encoder did not start (\(status))."])
        }

        let settings: [CFString: Any] = [
            kVTCompressionPropertyKey_RealTime: true,
            kVTCompressionPropertyKey_AllowFrameReordering: false,
            kVTCompressionPropertyKey_ProfileLevel: kVTProfileLevel_H264_High_AutoLevel,
            kVTCompressionPropertyKey_AverageBitRate: bitrate,
            kVTCompressionPropertyKey_ExpectedFrameRate: fps,
            // The stream is carried without loss, so a key frame is only needed when somebody asks.
            kVTCompressionPropertyKey_MaxKeyFrameInterval: 3600,
            kVTCompressionPropertyKey_ColorPrimaries: kCVImageBufferColorPrimaries_ITU_R_709_2,
            kVTCompressionPropertyKey_TransferFunction: kCVImageBufferTransferFunction_ITU_R_709_2,
            kVTCompressionPropertyKey_YCbCrMatrix: kCVImageBufferYCbCrMatrix_ITU_R_709_2,
        ]
        VTSessionSetProperties(session, propertyDictionary: settings as CFDictionary)
        // Past this the letters break up; a frame left out is better than one that cannot be read. On its own, so
        // that an encoder which does not know it still takes the rest.
        VTSessionSetProperty(session, key: kVTCompressionPropertyKey_MaxAllowedFrameQP, value: 34 as CFNumber)

        let configuration = SCStreamConfiguration()
        configuration.width = size.0
        configuration.height = size.1
        configuration.minimumFrameInterval = CMTime(value: 1, timescale: CMTimeScale(fps))
        configuration.pixelFormat = kCVPixelFormatType_420YpCbCr8BiPlanarVideoRange
        // Said outright: a Mac's display is often wider in color than the screen this is shown on, and its numbers
        // taken as they are come out pale there.
        configuration.colorSpaceName = CGColorSpace.sRGB
        configuration.colorMatrix = CGDisplayStream.yCbCrMatrix_ITU_R_709_2
        configuration.queueDepth = 5
        configuration.showsCursor = true

        let capture = SCStream(filter: SCContentFilter(display: display, excludingWindows: []), configuration: configuration, delegate: self)
        try capture.addStreamOutput(self, type: .screen, sampleHandlerQueue: queue)
        queue.sync {
            encoder = session
            stream = capture
            width = size.0
            height = size.1
            mostBits = bitrate
            bits = bitrate
            var body = Data()
            body.append(big: UInt16(size.0))
            body.append(big: UInt16(size.1))
            link.send(1, body)
        }
        try await capture.startCapture()
    }

    func stream(_ stream: SCStream, didStopWithError error: Error) { quit("the capture stopped: \(error.localizedDescription)") }

    // Called on the queue. Only a frame that changed something carries a picture.
    func stream(_ stream: SCStream, didOutputSampleBuffer sample: CMSampleBuffer, of type: SCStreamOutputType) {
        guard type == .screen, let picture = sample.imageBuffer else { return }
        latest = picture
        latestTime = sample.presentationTimeStamp
        changed = DispatchTime.now()
        sharpened = 0
        encodeLatest()
    }

    func askForKeyFrame() {
        keyWanted = true
        encodeLatest()
    }

    func arrived() {
        guard !onTheWay.isEmpty else { return }
        let sent = onTheWay.removeFirst()
        slowest = max(slowest, Double(DispatchTime.now().uptimeNanoseconds - sent.uptimeNanoseconds) / 1_000_000_000)
        if owed { encodeLatest() }
    }

    func sharpen() {
        guard latest != nil, sharpened < 6, onTheWay.isEmpty, DispatchTime.now().uptimeNanoseconds - changed.uptimeNanoseconds > 150_000_000 else { return }
        sharpened += 1
        encodeLatest()
    }

    // Once a second: less is asked of the network when frames took long to arrive, and more again when they do not.
    func adapt() {
        guard let session = encoder else { return }
        var late = slowest
        if let oldest = onTheWay.first { late = max(late, Double(DispatchTime.now().uptimeNanoseconds - oldest.uptimeNanoseconds) / 1_000_000_000) }
        slowest = 0

        // One late second is a hiccup of the network, which sending less does not cure. Two running are too much sent.
        lateFor = late > 0.25 ? lateFor + 1 : 0
        let wanted = lateFor >= 2 ? max(min(4_000_000, mostBits), bits * 7 / 10) : late < 0.15 ? min(mostBits, bits * 125 / 100) : bits
        if wanted == bits { return }
        bits = wanted
        VTSessionSetProperty(session, key: kVTCompressionPropertyKey_AverageBitRate, value: wanted as CFNumber)
    }

    // While the network is behind, frames are passed over before they are encoded: one dropped afterwards would
    // spoil those that build on it. The newest is sent as soon as there is room, so a still screen is never stale.
    private func encodeLatest() {
        guard let session = encoder, let picture = latest else { return }
        if onTheWay.count >= mostOnTheWay {
            owed = true
            return
        }

        owed = false
        onTheWay.append(DispatchTime.now())
        let force = keyWanted
        keyWanted = false
        let properties = force ? [kVTEncodeFrameOptionKey_ForceKeyFrame: true] as CFDictionary : nil
        let time = latestTime
        VTCompressionSessionEncodeFrame(session, imageBuffer: picture, presentationTimeStamp: CMClockGetTime(CMClockGetHostTimeClock()),
            duration: .invalid, frameProperties: properties, infoFlagsOut: nil) { status, _, encoded in
            guard status == noErr, let encoded else {
                self.queue.async { if !self.onTheWay.isEmpty { self.onTheWay.removeLast() } }
                return
            }
            let (bytes, key) = Screen.annexB(encoded)
            self.queue.async {
                var body = Data(capacity: bytes.count + 9)
                body.append(big: UInt64(max(0, time.seconds) * 1_000_000))
                body.append(key ? 1 : 0)
                body.append(bytes)
                self.link.send(2, body)
            }
        }
    }

    // What decoders take as a plain stream: each unit behind a start code, the parameter sets before a key frame.
    private static func annexB(_ sample: CMSampleBuffer) -> (Data, Bool) {
        let start: [UInt8] = [0, 0, 0, 1]
        let attachments = CMSampleBufferGetSampleAttachmentsArray(sample, createIfNecessary: false) as? [[CFString: Any]]
        let key = !((attachments?.first?[kCMSampleAttachmentKey_NotSync] as? Bool) ?? false)
        var out = Data()
        if key, let format = sample.formatDescription {
            var count = 0
            CMVideoFormatDescriptionGetH264ParameterSetAtIndex(format, parameterSetIndex: 0, parameterSetPointerOut: nil, parameterSetSizeOut: nil, parameterSetCountOut: &count, nalUnitHeaderLengthOut: nil)
            for index in 0..<count {
                var pointer: UnsafePointer<UInt8>?
                var length = 0
                CMVideoFormatDescriptionGetH264ParameterSetAtIndex(format, parameterSetIndex: index, parameterSetPointerOut: &pointer, parameterSetSizeOut: &length, parameterSetCountOut: nil, nalUnitHeaderLengthOut: nil)
                if let pointer {
                    out.append(contentsOf: start)
                    out.append(pointer, count: length)
                }
            }
        }

        if let block = sample.dataBuffer, let data = try? block.dataBytes() {
            var at = 0
            while at + 4 <= data.count {
                let length = Int(data.number(UInt32.self, at: at))
                at += 4
                if length <= 0 || at + length > data.count { break }
                out.append(contentsOf: start)
                out.append(data.subdata(in: data.startIndex + at..<data.startIndex + at + length))
                at += length
            }
        }

        return (out, key)
    }
}

// MARK: - The mouse and the keyboard

final class Input {
    private let source = CGEventSource(stateID: .hidSystemState)
    private var position = CGPoint.zero
    private var buttons = Set<UInt8>()
    private var keys = Set<UInt16>()
    private var lastClick = Date.distantPast
    private var lastClickAt = CGPoint.zero
    private var clicks: Int64 = 1

    // From a place in the picture to one on the display, which macOS measures in points.
    private func point(_ x: UInt16, _ y: UInt16, _ width: Int, _ height: Int) -> CGPoint {
        let display = CGDisplayBounds(CGMainDisplayID())
        return CGPoint(x: display.minX + CGFloat(x) * display.width / CGFloat(max(1, width)),
                       y: display.minY + CGFloat(y) * display.height / CGFloat(max(1, height)))
    }

    func move(_ x: UInt16, _ y: UInt16, _ width: Int, _ height: Int) {
        position = point(x, y, width, height)
        let type: CGEventType = buttons.contains(0) ? .leftMouseDragged : buttons.contains(1) ? .rightMouseDragged : buttons.isEmpty ? .mouseMoved : .otherMouseDragged
        let button: CGMouseButton = buttons.contains(1) ? .right : buttons.contains(2) ? .center : .left
        CGEvent(mouseEventSource: source, mouseType: type, mouseCursorPosition: position, mouseButton: button)?.post(tap: .cghidEventTap)
    }

    func button(_ which: UInt8, _ down: Bool) {
        guard which < 3, down ? buttons.insert(which).inserted : buttons.remove(which) != nil else { return }
        if down {
            // macOS does not count clicks of events it is handed, so a double click has to be said to be one.
            let close = abs(position.x - lastClickAt.x) < 5 && abs(position.y - lastClickAt.y) < 5
            clicks = close && Date().timeIntervalSince(lastClick) < NSEvent.doubleClickInterval ? clicks + 1 : 1
            lastClick = Date()
            lastClickAt = position
        }

        let types: [(CGEventType, CGEventType, CGMouseButton)] = [(.leftMouseDown, .leftMouseUp, .left), (.rightMouseDown, .rightMouseUp, .right), (.otherMouseDown, .otherMouseUp, .center)]
        let (pressed, released, button) = types[Int(which)]
        let event = CGEvent(mouseEventSource: source, mouseType: down ? pressed : released, mouseCursorPosition: position, mouseButton: button)
        event?.setIntegerValueField(.mouseEventClickState, value: clicks)
        event?.post(tap: .cghidEventTap)
    }

    func wheel(_ dx: Int16, _ dy: Int16) {
        CGEvent(scrollWheelEvent2Source: source, units: .pixel, wheelCount: 2, wheel1: Int32(dy), wheel2: Int32(dx), wheel3: 0)?.post(tap: .cghidEventTap)
    }

    private var flags: CGEventFlags {
        var flags: CGEventFlags = []
        if keys.contains(55) || keys.contains(54) { flags.insert(.maskCommand) }
        if keys.contains(56) || keys.contains(60) { flags.insert(.maskShift) }
        if keys.contains(58) || keys.contains(61) { flags.insert(.maskAlternate) }
        if keys.contains(59) || keys.contains(62) { flags.insert(.maskControl) }
        return flags
    }

    func key(_ code: UInt16, _ down: Bool) {
        if down { keys.insert(code) } else if keys.remove(code) == nil { return }
        let event = CGEvent(keyboardEventSource: source, virtualKey: code, keyDown: down)
        event?.flags = flags
        event?.post(tap: .cghidEventTap)
    }

    func text(_ text: String) {
        for character in text {
            let units = Array(String(character).utf16)
            for down in [true, false] {
                let event = CGEvent(keyboardEventSource: source, virtualKey: 0, keyDown: down)
                event?.keyboardSetUnicodeString(stringLength: units.count, unicodeString: units)
                event?.post(tap: .cghidEventTap)
            }
        }
    }

    func releaseAll() {
        for code in keys { key(code, false) }
        for which in buttons { button(which, false) }
    }
}

// MARK: - The clipboard

// Text copied on either side is put on the other's. Looked at on the main thread, which the pasteboard likes.
final class Clipboard {
    static let longest = 1_000_000
    private var seen = NSPasteboard.general.changeCount
    private var timer: DispatchSourceTimer?

    func watch(_ copied: @escaping (String) -> Void) {
        let timer = DispatchSource.makeTimerSource(queue: .main)
        timer.schedule(deadline: .now() + 0.5, repeating: 0.4)
        timer.setEventHandler {
            let board = NSPasteboard.general
            guard board.changeCount != self.seen else { return }
            self.seen = board.changeCount

            // What a password manager marks as not to be passed on stays on the Mac.
            guard board.types?.contains(NSPasteboard.PasteboardType("org.nspasteboard.ConcealedType")) != true,
                  let text = board.string(forType: .string), !text.isEmpty, text.utf8.count <= Clipboard.longest else { return }
            copied(text)
        }
        timer.resume()
        self.timer = timer
    }

    func put(_ text: String) {
        DispatchQueue.main.async {
            let board = NSPasteboard.general
            board.clearContents()
            board.setString(text, forType: .string)
            self.seen = board.changeCount
        }
    }
}

// MARK: - Start

guard let tokenFile = option("--token-file"), let portFile = option("--port-file"),
      let token = try? String(contentsOfFile: tokenFile, encoding: .utf8).trimmingCharacters(in: .whitespacesAndNewlines),
      token.utf8.count >= 16 else {
    quit("--token-file (at least 16 characters) and --port-file are needed")
}

// Used once: whoever starts the helper writes a new one.
try? FileManager.default.removeItem(atPath: tokenFile)

let queue = DispatchQueue(label: "sh.elio.desktop-host", qos: .userInteractive)
let input = Input()
let clipboard = Clipboard()
var link: Link?
var screen: Screen?

func allowed() -> (screen: Bool, input: Bool) { (CGPreflightScreenCaptureAccess(), AXIsProcessTrusted()) }

func begin(_ client: Link) {
    var told: (Bool, Bool)?
    var capturing = false

    DispatchQueue.main.async {
        clipboard.watch { text in queue.async { client.send(10, Data(text.utf8)) } }
    }

    // Looked at every second, so that Elio learns of a permission as soon as it is given.
    let look = DispatchSource.makeTimerSource(queue: queue)
    look.schedule(deadline: .now(), repeating: 1)
    look.setEventHandler {
        screen?.adapt()
        let now = allowed()
        if told == nil || told! != (now.screen, now.input) {
            told = (now.screen, now.input)
            client.send(3, Data([now.screen ? 1 : 0, now.input ? 1 : 0]))
        }

        if now.screen && !capturing {
            capturing = true
            let capture = screen!
            Task {
                do {
                    try await capture.start(maxWidth: Int(option("--max-width") ?? "") ?? 1920, fps: Int(option("--fps") ?? "") ?? 60, bitrate: Int(option("--bitrate") ?? "") ?? 20_000_000)
                } catch {
                    queue.async {
                        print("capture: \(error.localizedDescription)")
                        client.send(5, Data(error.localizedDescription.utf8))
                    }
                }
            }
        }
    }
    look.resume()
    lookout = look

    let still = DispatchSource.makeTimerSource(queue: queue)
    still.schedule(deadline: .now() + 1, repeating: 0.1)
    still.setEventHandler { screen?.sharpen() }
    still.resume()
    sharpener = still
}

var lookout: DispatchSourceTimer?
var sharpener: DispatchSourceTimer?

do {
    let parameters = NWParameters.tcp
    parameters.requiredLocalEndpoint = NWEndpoint.hostPort(host: "127.0.0.1", port: .any)
    (parameters.defaultProtocolStack.transportProtocol as? NWProtocolTCP.Options)?.noDelay = true
    let listener = try NWListener(using: parameters)
    listener.stateUpdateHandler = { state in
        if case .ready = state, let port = listener.port {
            try? "\(port.rawValue)\n".write(toFile: portFile, atomically: true, encoding: .utf8)
            print("listening on \(port.rawValue)")
        }
        if case .failed(let error) = state { quit("could not listen: \(error)") }
    }
    listener.newConnectionHandler = { connection in
        // One client, the first: a second is turned away.
        guard link == nil else { return connection.cancel() }
        let client = Link(connection, queue)
        link = client
        screen = Screen(client, queue)
        client.welcomed = { begin(client) }
        client.message = { type, body in
            guard let screen else { return }
            switch type {
            case 2 where body.count == 4:
                input.move(body.number(UInt16.self, at: 0), body.number(UInt16.self, at: 2), screen.width, screen.height)
            case 3 where body.count == 6:
                input.move(body.number(UInt16.self, at: 2), body.number(UInt16.self, at: 4), screen.width, screen.height)
                input.button(body[body.startIndex], body[body.startIndex + 1] != 0)
            case 4 where body.count == 4:
                input.wheel(Int16(bitPattern: body.number(UInt16.self, at: 0)), Int16(bitPattern: body.number(UInt16.self, at: 2)))
            case 5 where body.count == 3:
                input.key(body.number(UInt16.self, at: 0), body[body.startIndex + 2] != 0)
            case 6:
                if let text = String(data: body, encoding: .utf8) { input.text(text) }
            case 7 where body.count == 8:
                client.send(4, body)
            case 8:
                screen.askForKeyFrame()
            case 9:
                screen.arrived()
            case 10:
                if let text = String(data: body, encoding: .utf8) { clipboard.put(text) }
            default:
                break
            }
        }
        client.start(token: Data(token.utf8))
    }
    listener.start(queue: queue)

    // Left alone, it does not stay around.
    queue.asyncAfter(deadline: .now() + 60) {
        if link?.authorised != true { quit("nobody came") }
    }

    atexit { input.releaseAll() }

    // Asking is what puts the helper into the lists in System Settings, and shows macOS's own question.
    if !CGPreflightScreenCaptureAccess() { CGRequestScreenCaptureAccess() }
    _ = AXIsProcessTrustedWithOptions([kAXTrustedCheckOptionPrompt.takeUnretainedValue() as String: true] as CFDictionary)

    let app = NSApplication.shared
    app.setActivationPolicy(.accessory)
    app.run()
    withExtendedLifetime(listener) {}
} catch {
    quit("could not start: \(error)")
}
