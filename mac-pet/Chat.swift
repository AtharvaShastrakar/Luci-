// Chat.swift: Luci Chat, a tiny private messenger between two Lucis (Mac <-> Windows).
//
// How a note travels
//   Both Lucis share one pairing code. From it each side derives (PBKDF2-HMAC-SHA1, 50 000
//   rounds) an AES-256 key, an HMAC-SHA256 key and a secret channel name on the free public
//   relay ntfy.sh. Every packet is sealed with AES-256-CBC + HMAC-SHA256, so the relay only
//   ever sees scrambled base64. ntfy.sh keeps notes for 12 hours, so a note sent while the
//   other computer is off still arrives when it comes back.
//
// The Windows version (windows-pet/ChatProtocol.cs) speaks exactly the same protocol.

import AppKit
import CommonCrypto

// MARK: - Protocol

enum LuciCrypto {
    static let alphabet = Array("ABCDEFGHJKLMNPQRSTUVWXYZ23456789")   // no 0/O, 1/I lookalikes

    /// 16 random characters (80 bits), shown as XXXX-XXXX-XXXX-XXXX
    static func newCode() -> String {
        let bytes = randomBytes(16)
        return pretty(String(bytes.map { alphabet[Int($0) % 32] }))
    }

    static func normalize(_ code: String) -> String {
        String(code.uppercased().filter { $0.isASCII && ($0.isLetter || $0.isNumber) })
    }

    static func pretty(_ code: String) -> String {
        let n = Array(normalize(code))
        return stride(from: 0, to: n.count, by: 4).map { String(n[$0..<min($0 + 4, n.count)]) }.joined(separator: "-")
    }

    struct Keys { let enc: [UInt8]; let mac: [UInt8]; let topic: String }

    static func derive(_ code: String) -> Keys {
        let pwd = normalize(code)
        let salt = Array("luci-chat-v1".utf8)
        var out = [UInt8](repeating: 0, count: 80)
        CCKeyDerivationPBKDF(CCPBKDFAlgorithm(kCCPBKDF2), pwd, pwd.utf8.count, salt, salt.count,
                             CCPseudoRandomAlgorithm(kCCPRFHmacAlgSHA1), 50_000, &out, out.count)
        let topic = "luci-" + out[64..<80].map { String(format: "%02x", $0) }.joined()
        return Keys(enc: Array(out[0..<32]), mac: Array(out[32..<64]), topic: topic)
    }

    static func hmac(_ key: [UInt8], _ data: [UInt8]) -> [UInt8] {
        var tag = [UInt8](repeating: 0, count: 32)
        CCHmac(CCHmacAlgorithm(kCCHmacAlgSHA256), key, key.count, data, data.count, &tag)
        return tag
    }

    /// base64( iv[16] | AES-256-CBC-PKCS7(plain) | HMAC-SHA256(mac, iv | ciphertext)[32] )
    static func seal(_ plain: Data, _ k: Keys) -> String? {
        let iv = randomBytes(16)
        let input = [UInt8](plain)
        var out = [UInt8](repeating: 0, count: input.count + 16)
        var moved = 0
        let st = CCCrypt(CCOperation(kCCEncrypt), CCAlgorithm(kCCAlgorithmAES), CCOptions(kCCOptionPKCS7Padding),
                         k.enc, 32, iv, input, input.count, &out, out.count, &moved)
        guard st == kCCSuccess else { return nil }
        let body = iv + out[0..<moved]
        return Data(body + hmac(k.mac, body)).base64EncodedString()
    }

    static func open(_ b64: String, _ k: Keys) -> Data? {
        guard let raw = Data(base64Encoded: b64.trimmingCharacters(in: .whitespacesAndNewlines)),
              raw.count >= 16 + 16 + 32 else { return nil }
        let bytes = [UInt8](raw)
        let body = Array(bytes[0..<(bytes.count - 32)])
        let tag = Array(bytes[(bytes.count - 32)...])
        let want = hmac(k.mac, body)
        var diff: UInt8 = 0
        for i in 0..<32 { diff |= want[i] ^ tag[i] }
        guard diff == 0 else { return nil }     // not ours, or tampered with
        let iv = Array(body[0..<16]), ct = Array(body[16...])
        var out = [UInt8](repeating: 0, count: ct.count + 16)
        var moved = 0
        let st = CCCrypt(CCOperation(kCCDecrypt), CCAlgorithm(kCCAlgorithmAES), CCOptions(kCCOptionPKCS7Padding),
                         k.enc, 32, iv, ct, ct.count, &out, out.count, &moved)
        guard st == kCCSuccess else { return nil }
        return Data(out[0..<moved])
    }
}

func randomBytes(_ n: Int) -> [UInt8] {
    var b = [UInt8](repeating: 0, count: n)
    _ = SecRandomCopyBytes(kSecRandomDefault, n, &b)
    return b
}

func randomHex(_ n: Int) -> String { randomBytes(n).map { String(format: "%02x", $0) }.joined() }

/// What goes inside the encryption. k: msg | poke | hello | state | bye
struct Packet: Codable {
    var v: Int?
    var k: String
    var id: String
    var from: String
    var name: String
    var text: String?
    var ts: Double
    var st: String?      // sender's presence: online | away | offline
}

/// Connection to the relay: one WebSocket to listen, plain HTTPS POSTs to send.
final class ChatLink {
    static let host = "ntfy.sh"
    let keys: LuciCrypto.Keys
    let deviceId: String
    var onPacket: ((Packet) -> Void)?
    var onConnection: ((Bool) -> Void)?
    private(set) var connected = false

    private let session: URLSession
    private var ws: URLSessionWebSocketTask?
    private var stopped = true
    private var retry = 2.0
    private var lastHeard = Date()
    private var watchdog: Timer?
    private var recent: [String] = []
    private let lastIdKey = "chatLastId"

    init(code: String, deviceId: String) {
        keys = LuciCrypto.derive(code)
        self.deviceId = deviceId
        let cfg = URLSessionConfiguration.default
        cfg.timeoutIntervalForRequest = 120
        session = URLSession(configuration: cfg)
    }

    func start() {
        guard stopped else { return }
        stopped = false
        connect()
        // ntfy sends a keepalive every 45 s; silence for longer means the line died quietly
        watchdog = Timer.scheduledTimer(withTimeInterval: 15, repeats: true) { [weak self] _ in
            guard let self = self, self.ws != nil, Date().timeIntervalSince(self.lastHeard) > 100 else { return }
            self.dropped()
        }
    }

    func stop() {
        stopped = true
        watchdog?.invalidate(); watchdog = nil
        ws?.cancel(with: .goingAway, reason: nil); ws = nil
        setConnected(false)
    }

    /// after the Mac wakes up, don't wait for the watchdog
    func reconnectNow() {
        guard !stopped else { return }
        ws?.cancel(); ws = nil
        retry = 2
        connect()
    }

    private func connect() {
        guard !stopped, ws == nil else { return }
        // pick up where we left off; on a brand-new link, anything from the last 12 hours
        let since = UserDefaults.standard.string(forKey: lastIdKey) ?? "12h"
        guard let url = URL(string: "wss://\(ChatLink.host)/\(keys.topic)/ws?since=\(since)") else { return }
        let t = session.webSocketTask(with: url)
        ws = t
        lastHeard = Date()
        t.resume()
        receive(t)
    }

    private func receive(_ t: URLSessionWebSocketTask) {
        t.receive { [weak self] result in
            DispatchQueue.main.async {
                guard let self = self, t === self.ws else { return }
                switch result {
                case .success(let m):
                    self.lastHeard = Date()
                    switch m {
                    case .string(let s): self.handle(Data(s.utf8))
                    case .data(let d): self.handle(d)
                    @unknown default: break
                    }
                    self.receive(t)
                case .failure:
                    self.dropped()
                }
            }
        }
    }

    private func dropped() {
        ws?.cancel(); ws = nil
        setConnected(false)
        guard !stopped else { return }
        let wait = retry
        retry = min(retry * 2, 60)
        DispatchQueue.main.asyncAfter(deadline: .now() + wait) { [weak self] in self?.connect() }
    }

    private func setConnected(_ up: Bool) {
        guard up != connected else { return }
        connected = up
        onConnection?(up)
    }

    private func handle(_ d: Data) {
        guard let o = (try? JSONSerialization.jsonObject(with: d)) as? [String: Any],
              let ev = o["event"] as? String else { return }
        if ev == "open" { retry = 2; setConnected(true); return }
        guard ev == "message", let id = o["id"] as? String, let body = o["message"] as? String else { return }
        UserDefaults.standard.set(id, forKey: lastIdKey)
        guard !remember(id),
              let plain = LuciCrypto.open(body, keys),
              let p = try? JSONDecoder().decode(Packet.self, from: plain),
              p.from != deviceId, !remember(p.id) else { return }
        onPacket?(p)
    }

    /// true if this id was seen before
    @discardableResult
    private func remember(_ id: String) -> Bool {
        if recent.contains(id) { return true }
        recent.append(id)
        if recent.count > 400 { recent.removeFirst(100) }
        return false
    }

    private func request(_ p: Packet) -> URLRequest? {
        guard let json = try? JSONEncoder().encode(p), let body = LuciCrypto.seal(json, keys),
              let url = URL(string: "https://\(ChatLink.host)/\(keys.topic)") else { return nil }
        var req = URLRequest(url: url, timeoutInterval: 20)
        req.httpMethod = "POST"
        req.httpBody = Data(body.utf8)
        req.setValue("no", forHTTPHeaderField: "Firebase")   // don't forward to phone push services
        return req
    }

    func send(_ p: Packet, done: @escaping (Bool) -> Void) {
        guard let req = request(p) else { done(false); return }
        remember(p.id)
        session.dataTask(with: req) { [weak self] data, resp, _ in
            let ok = (resp as? HTTPURLResponse)?.statusCode == 200
            let rid = (data.flatMap { try? JSONSerialization.jsonObject(with: $0) } as? [String: Any])?["id"] as? String
            DispatchQueue.main.async {
                if let rid = rid { self?.remember(rid) }
                done(ok)
            }
        }.resume()
    }

    /// used while quitting, when the main thread can't wait for callbacks
    func sendBlocking(_ p: Packet, timeout: Double) {
        guard let req = request(p) else { return }
        let sem = DispatchSemaphore(value: 0)
        session.dataTask(with: req) { _, _, _ in sem.signal() }.resume()
        _ = sem.wait(timeout: .now() + timeout)
    }
}

// MARK: - Conversation state

struct ChatEntry: Codable {
    var id: String
    var mine: Bool
    var kind: String          // msg | poke | info
    var text: String
    var ts: Double
    var sending: Bool?
    var failed: Bool?
}

final class ChatCenter {
    weak var pet: Pet?
    private let d = UserDefaults.standard
    private(set) var link: ChatLink?
    private(set) var entries: [ChatEntry] = []
    var window: ChatWindowController?
    var unread = 0 { didSet { if unread != oldValue { pet?.chatUnreadChanged() } } }
    private(set) var connected = false
    private var helloAt = 0.0
    private var lastBeat = 0.0
    private var myState = "online"
    private var timer: Timer?
    let deviceId: String

    var code: String? { d.string(forKey: "chatCode") }
    var isCreator: Bool { d.bool(forKey: "chatCreator") }
    var myName: String {
        get { d.string(forKey: "chatName") ?? "" }
        set { d.set(newValue, forKey: "chatName") }
    }
    var partnerKnown: Bool { d.string(forKey: "chatPartner") != nil }
    var partnerName: String { d.string(forKey: "chatPartner") ?? "your person" }
    var partnerState: String {
        get { d.string(forKey: "chatPartnerState") ?? "offline" }
        set { d.set(newValue, forKey: "chatPartnerState") }
    }
    var partnerSeen: Double {
        get { d.double(forKey: "chatPartnerSeen") }
        set { d.set(newValue, forKey: "chatPartnerSeen") }
    }
    var now: Double { Date().timeIntervalSince1970 }

    static var historyURL: URL {
        let dir = FileManager.default.urls(for: .applicationSupportDirectory, in: .userDomainMask)[0].appendingPathComponent("Luci")
        try? FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
        return dir.appendingPathComponent("chat.json")
    }

    init(pet: Pet) {
        self.pet = pet
        if let id = d.string(forKey: "chatDevice") { deviceId = id }
        else { deviceId = randomHex(8); d.set(deviceId, forKey: "chatDevice") }
        load()
        if code != nil { startLink() }
        timer = Timer.scheduledTimer(withTimeInterval: 20, repeats: true) { [weak self] _ in self?.tick() }
        NSWorkspace.shared.notificationCenter.addObserver(forName: NSWorkspace.didWakeNotification, object: nil, queue: .main) { [weak self] _ in
            self?.link?.reconnectNow()
        }
        NotificationCenter.default.addObserver(forName: NSApplication.willTerminateNotification, object: nil, queue: nil) { [weak self] _ in
            self?.goodbye()
        }
    }

    // MARK: pairing

    func createCode(name: String) -> String {
        let c = LuciCrypto.newCode()
        setPaired(code: c, name: name, creator: true)
        return c
    }

    func join(code raw: String, name: String) -> Bool {
        let n = LuciCrypto.normalize(raw)
        guard n.count == 16 else { return false }
        setPaired(code: LuciCrypto.pretty(n), name: name, creator: false)
        return true
    }

    private func setPaired(code c: String, name: String, creator: Bool) {
        link?.stop(); link = nil
        myName = name
        d.set(c, forKey: "chatCode")
        d.set(creator, forKey: "chatCreator")
        for k in ["chatLastId", "chatPartner", "chatPartnerState", "chatPartnerSeen"] { d.removeObject(forKey: k) }
        entries = []
        save()
        unread = 0
        startLink()
        pet?.chatUnreadChanged()
    }

    func unpair() {
        if let l = link { l.send(packet("bye", nil)) { _ in } ; l.stop() }
        link = nil
        connected = false
        for k in ["chatCode", "chatCreator", "chatLastId", "chatPartner", "chatPartnerState", "chatPartnerSeen"] { d.removeObject(forKey: k) }
        entries = []
        save()
        unread = 0
        pet?.chatUnreadChanged()
        window?.refreshAll()
    }

    // MARK: link

    private func startLink() {
        guard let c = code else { return }
        let l = ChatLink(code: c, deviceId: deviceId)
        l.onConnection = { [weak self] up in self?.connectionChanged(up) }
        l.onPacket = { [weak self] p in self?.received(p) }
        link = l
        helloAt = 0
        l.start()
    }

    private func connectionChanged(_ up: Bool) {
        connected = up
        // "hello" asks the other Luci to answer with its state, so both know who's around
        if up && now - helloAt > 600 { helloAt = now; sendControl("hello") }
        window?.refreshHeader()
    }

    private func packet(_ kind: String, _ text: String?) -> Packet {
        Packet(v: 1, k: kind, id: randomHex(8), from: deviceId, name: myName, text: text, ts: now, st: myState)
    }

    private func sendControl(_ kind: String) {
        lastBeat = now
        link?.send(packet(kind, nil)) { _ in }
    }

    private func tick() {
        guard link != nil else { return }
        let anyInput = CGEventType(rawValue: UInt32.max)!
        let idle = CGEventSource.secondsSinceLastEventType(.combinedSessionState, eventType: anyInput)
        let st = idle > 300 ? "away" : "online"
        if st != myState { myState = st; sendControl("state") }
        else if connected && now - lastBeat > 1800 { sendControl("state") }   // heartbeat
        window?.refreshHeader()
    }

    func goodbye() {
        guard let l = link, connected else { return }
        myState = "offline"
        l.sendBlocking(packet("bye", nil), timeout: 1.5)
    }

    private func received(_ p: Packet) {
        let wasKnown = partnerKnown
        let name = p.name.trimmingCharacters(in: .whitespacesAndNewlines)
        if !name.isEmpty { d.set(String(name.prefix(40)), forKey: "chatPartner") }
        else if !wasKnown { d.set("your person", forKey: "chatPartner") }
        partnerSeen = now
        partnerState = p.k == "bye" ? "offline" : (p.st ?? "online")

        if !wasKnown {
            add(ChatEntry(id: randomHex(8), mine: false, kind: "info", text: "You and \(partnerName) are linked 💕", ts: now))
            pet?.chatPartnerJoined(partnerName)
            window?.refreshAll()
        }
        switch p.k {
        case "hello":
            sendControl("state")
        case "msg":
            guard let text = p.text, !text.isEmpty, !entries.contains(where: { $0.id == p.id }) else { break }
            add(ChatEntry(id: p.id, mine: false, kind: "msg", text: text, ts: p.ts))
            let looking = window?.isActive == true
            if !looking { unread += 1 }
            pet?.chatMessageArrived(from: partnerName, text: text, quiet: looking)
        case "poke":
            guard !entries.contains(where: { $0.id == p.id }) else { break }
            add(ChatEntry(id: p.id, mine: false, kind: "poke", text: "👉 \(partnerName) poked you", ts: p.ts))
            pet?.chatPoked(by: partnerName)
        default:
            break
        }
        window?.refreshHeader()
    }

    // MARK: sending

    var canSend: Bool { link != nil }

    func sendText(_ raw: String) {
        let text = String(raw.trimmingCharacters(in: .whitespacesAndNewlines).prefix(1000))
        guard !text.isEmpty, canSend else { return }
        let p = packet("msg", text)
        add(ChatEntry(id: p.id, mine: true, kind: "msg", text: text, ts: p.ts, sending: true, failed: nil))
        deliver(p, attempt: 1)
        pet?.chatMessageSent()
    }

    func sendPoke() {
        guard canSend else { return }
        let p = packet("poke", nil)
        add(ChatEntry(id: p.id, mine: true, kind: "poke", text: "👉 You poked \(partnerName)", ts: p.ts))
        deliver(p, attempt: 1)
        pet?.chatPokeSent()
    }

    func retry(_ id: String) {
        guard let i = entries.firstIndex(where: { $0.id == id && $0.mine }) else { return }
        let e = entries[i]
        entries[i].failed = nil
        entries[i].sending = true
        changed()
        deliver(Packet(v: 1, k: e.kind == "poke" ? "poke" : "msg", id: e.id, from: deviceId, name: myName,
                       text: e.kind == "poke" ? nil : e.text, ts: e.ts, st: myState), attempt: 1)
    }

    private func deliver(_ p: Packet, attempt: Int) {
        guard let l = link else { mark(p.id, failed: true); return }
        l.send(p) { [weak self] ok in
            guard let self = self else { return }
            if ok { self.mark(p.id, failed: false) }
            else if attempt < 3 {
                DispatchQueue.main.asyncAfter(deadline: .now() + Double(attempt) * 3) { self.deliver(p, attempt: attempt + 1) }
            } else { self.mark(p.id, failed: true) }
        }
    }

    private func mark(_ id: String, failed: Bool) {
        guard let i = entries.firstIndex(where: { $0.id == id }) else { return }
        entries[i].sending = nil
        entries[i].failed = failed ? true : nil
        changed()
    }

    // MARK: history

    private func add(_ e: ChatEntry) {
        entries.append(e)
        if entries.count > 1000 { entries.removeFirst(entries.count - 1000) }
        changed()
    }

    private func changed() {
        save()
        window?.reloadMessages()
    }

    private func load() {
        guard let data = try? Data(contentsOf: ChatCenter.historyURL),
              let list = try? JSONDecoder().decode([ChatEntry].self, from: data) else { return }
        entries = list.map { e in
            var e = e
            if e.sending == true { e.sending = nil; e.failed = true }   // quit before it went out
            return e
        }
    }

    private func save() {
        if let data = try? JSONEncoder().encode(entries) { try? data.write(to: ChatCenter.historyURL, options: .atomic) }
    }

    // MARK: window

    func openWindow() {
        if window == nil { window = ChatWindowController(center: self) }
        window?.show()
        unread = 0
    }

    func presence() -> (String, NSColor) {
        if code == nil { return ("not linked yet", .secondaryLabelColor) }
        if !partnerKnown { return ("waiting for them to join…", .secondaryLabelColor) }
        if !connected { return ("connecting…", .secondaryLabelColor) }
        let age = now - partnerSeen
        if partnerSeen == 0 { return ("offline", .secondaryLabelColor) }
        if partnerState == "offline" || age > 70 * 60 { return ("last seen " + ChatCenter.ago(age), .secondaryLabelColor) }
        if partnerState == "away" { return ("away", .systemOrange) }
        return ("online", .systemGreen)
    }

    static func ago(_ s: Double) -> String {
        if s < 90 { return "just now" }
        if s < 3600 { return "\(Int(s / 60)) min ago" }
        if s < 86400 { return "\(Int(s / 3600)) h ago" }
        return "\(Int(s / 86400)) d ago"
    }
}

// MARK: - Chat window

final class ChatWindowController: NSObject, NSWindowDelegate {
    unowned let center: ChatCenter
    let window: NSWindow
    private let chatView = NSView()
    private let pairView = NSView()

    private let nameLabel = NSTextField(labelWithString: "")
    private let statusLabel = NSTextField(labelWithString: "")
    private let dot = NSView()
    private let gear = NSPopUpButton(frame: .zero, pullsDown: true)
    let messages = MessagesView()
    private let scroll = NSScrollView()
    let input = NSTextField()

    private let myNameField = NSTextField()
    private let createBtn = NSButton()
    private let codeLabel = NSTextField(labelWithString: "")
    private let copyBtn = NSButton()
    private let waitLabel = NSTextField(wrappingLabelWithString: "")
    let joinField = NSTextField()
    private let joinBtn = NSButton()
    private let errorLabel = NSTextField(labelWithString: "")

    var isActive: Bool { window.isVisible && window.isKeyWindow && NSApp.isActive && showingChat }
    var showingChat: Bool { !chatView.isHidden }

    init(center: ChatCenter) {
        self.center = center
        window = NSWindow(contentRect: NSRect(x: 0, y: 0, width: 380, height: 560),
                          styleMask: [.titled, .closable, .miniaturizable, .resizable], backing: .buffered, defer: false)
        super.init()
        window.title = "Luci Chat"
        window.minSize = NSSize(width: 320, height: 460)
        window.isReleasedWhenClosed = false
        window.delegate = self
        window.center()
        window.setFrameAutosaveName("LuciChat")
        let content = window.contentView!
        for v in [chatView, pairView] {
            v.frame = content.bounds
            v.autoresizingMask = [.width, .height]
            content.addSubview(v)
        }
        buildChat()
        buildPair()
        refreshAll()
    }

    private func button(_ title: String, _ sel: Selector, _ b: NSButton = NSButton()) -> NSButton {
        b.title = title
        b.bezelStyle = .rounded
        b.target = self
        b.action = sel
        return b
    }

    private func buildChat() {
        let W = chatView.bounds.width, H = chatView.bounds.height

        let face = NSImageView(frame: NSRect(x: 12, y: H - 50, width: 40, height: 40))
        face.image = NSApp.applicationIconImage
        face.autoresizingMask = [.minYMargin]
        chatView.addSubview(face)

        nameLabel.frame = NSRect(x: 60, y: H - 30, width: W - 120, height: 20)
        nameLabel.font = .boldSystemFont(ofSize: 15)
        nameLabel.lineBreakMode = .byTruncatingTail
        nameLabel.autoresizingMask = [.width, .minYMargin]
        chatView.addSubview(nameLabel)

        dot.frame = NSRect(x: 61, y: H - 44, width: 8, height: 8)
        dot.wantsLayer = true
        dot.layer?.cornerRadius = 4
        dot.autoresizingMask = [.minYMargin]
        chatView.addSubview(dot)

        statusLabel.frame = NSRect(x: 73, y: H - 48, width: W - 133, height: 16)
        statusLabel.font = .systemFont(ofSize: 11)
        statusLabel.textColor = .secondaryLabelColor
        statusLabel.autoresizingMask = [.width, .minYMargin]
        chatView.addSubview(statusLabel)

        gear.frame = NSRect(x: W - 56, y: H - 42, width: 44, height: 26)
        gear.autoresizingMask = [.minXMargin, .minYMargin]
        gear.bezelStyle = .texturedRounded
        (gear.cell as? NSPopUpButtonCell)?.arrowPosition = .noArrow
        gear.addItem(withTitle: "")
        if let img = NSImage(systemSymbolName: "gearshape", accessibilityDescription: "Settings") { gear.item(at: 0)?.image = img }
        else { gear.item(at: 0)?.title = "⚙︎" }
        for (t, s) in [("Change my name…", #selector(changeName)), ("Show pairing code", #selector(showCode)), ("Unlink…", #selector(unlink))] {
            let it = NSMenuItem(title: t, action: s, keyEquivalent: "")
            it.target = self
            gear.menu?.addItem(it)
        }
        chatView.addSubview(gear)

        let line = NSBox(frame: NSRect(x: 0, y: H - 59, width: W, height: 1))
        line.boxType = .separator
        line.autoresizingMask = [.width, .minYMargin]
        chatView.addSubview(line)

        scroll.frame = NSRect(x: 0, y: 52, width: W, height: H - 52 - 59)
        scroll.autoresizingMask = [.width, .height]
        scroll.hasVerticalScroller = true
        scroll.drawsBackground = true
        scroll.backgroundColor = .textBackgroundColor
        scroll.documentView = messages
        messages.onRetry = { [weak self] id in self?.center.retry(id) }
        chatView.addSubview(scroll)

        let line2 = NSBox(frame: NSRect(x: 0, y: 51, width: W, height: 1))
        line2.boxType = .separator
        line2.autoresizingMask = [.width]
        chatView.addSubview(line2)

        let poke = button("👉", #selector(pokeClicked))
        poke.frame = NSRect(x: 8, y: 12, width: 40, height: 28)
        poke.toolTip = "Poke: their Luci jumps"
        chatView.addSubview(poke)
        let heart = button("❤️", #selector(heartClicked))
        heart.frame = NSRect(x: 48, y: 12, width: 40, height: 28)
        heart.toolTip = "Send a heart"
        chatView.addSubview(heart)

        input.frame = NSRect(x: 94, y: 15, width: W - 94 - 74, height: 24)
        input.autoresizingMask = [.width]
        input.placeholderString = "Message"
        input.font = .systemFont(ofSize: 13)
        input.target = self
        input.action = #selector(sendClicked)
        input.cell?.sendsActionOnEndEditing = false
        chatView.addSubview(input)

        let send = button("Send", #selector(sendClicked))
        send.frame = NSRect(x: W - 72, y: 12, width: 64, height: 30)
        send.autoresizingMask = [.minXMargin]
        chatView.addSubview(send)
    }

    private func buildPair() {
        let box = NSView(frame: NSRect(x: (pairView.bounds.width - 320) / 2, y: (pairView.bounds.height - 500) / 2, width: 320, height: 500))
        box.autoresizingMask = [.minXMargin, .maxXMargin, .minYMargin, .maxYMargin]
        pairView.addSubview(box)

        let icon = NSImageView(frame: NSRect(x: 128, y: 432, width: 64, height: 64))
        icon.image = NSApp.applicationIconImage
        box.addSubview(icon)

        let title = NSTextField(labelWithString: "Luci Chat")
        title.font = .boldSystemFont(ofSize: 20)
        title.alignment = .center
        title.frame = NSRect(x: 0, y: 402, width: 320, height: 26)
        box.addSubview(title)

        let sub = NSTextField(wrappingLabelWithString:
            "Link your Luci with your favourite person's Luci, on a Mac or a Windows PC. Your notes are locked with your secret pairing code.")
        sub.alignment = .center
        sub.textColor = .secondaryLabelColor
        sub.font = .systemFont(ofSize: 12)
        sub.frame = NSRect(x: 0, y: 350, width: 320, height: 48)
        box.addSubview(sub)

        let nameTitle = NSTextField(labelWithString: "Your name")
        nameTitle.font = .boldSystemFont(ofSize: 12)
        nameTitle.frame = NSRect(x: 0, y: 320, width: 320, height: 18)
        box.addSubview(nameTitle)
        myNameField.frame = NSRect(x: 0, y: 292, width: 320, height: 24)
        myNameField.placeholderString = "What should your Luci call you?"
        box.addSubview(myNameField)

        let newTitle = NSTextField(labelWithString: "Start a new link")
        newTitle.font = .boldSystemFont(ofSize: 12)
        newTitle.frame = NSRect(x: 0, y: 256, width: 320, height: 18)
        box.addSubview(newTitle)
        _ = button("Create a pairing code", #selector(createClicked), createBtn)
        createBtn.frame = NSRect(x: -4, y: 220, width: 200, height: 32)
        box.addSubview(createBtn)

        codeLabel.font = .monospacedSystemFont(ofSize: 20, weight: .bold)
        codeLabel.isSelectable = true
        codeLabel.frame = NSRect(x: 0, y: 222, width: 250, height: 28)
        box.addSubview(codeLabel)
        _ = button("Copy", #selector(copyCode), copyBtn)
        copyBtn.frame = NSRect(x: 250, y: 220, width: 74, height: 32)
        box.addSubview(copyBtn)

        waitLabel.font = .systemFont(ofSize: 12)
        waitLabel.textColor = .secondaryLabelColor
        waitLabel.frame = NSRect(x: 0, y: 150, width: 320, height: 64)
        box.addSubview(waitLabel)

        let joinTitle = NSTextField(labelWithString: "Got a code from someone?")
        joinTitle.font = .boldSystemFont(ofSize: 12)
        joinTitle.frame = NSRect(x: 0, y: 112, width: 320, height: 18)
        box.addSubview(joinTitle)
        joinField.frame = NSRect(x: 0, y: 82, width: 236, height: 24)
        joinField.placeholderString = "XXXX-XXXX-XXXX-XXXX"
        joinField.font = .monospacedSystemFont(ofSize: 13, weight: .regular)
        joinField.target = self
        joinField.action = #selector(joinClicked)
        joinField.cell?.sendsActionOnEndEditing = false
        box.addSubview(joinField)
        _ = button("Join", #selector(joinClicked), joinBtn)
        joinBtn.frame = NSRect(x: 240, y: 78, width: 84, height: 32)
        box.addSubview(joinBtn)

        errorLabel.textColor = .systemRed
        errorLabel.font = .systemFont(ofSize: 12)
        errorLabel.frame = NSRect(x: 0, y: 50, width: 320, height: 18)
        box.addSubview(errorLabel)
    }

    // MARK: refresh

    func show() {
        refreshAll()
        NSApp.setActivationPolicy(.regular)      // Dock icon + ⌘-Tab while chatting
        if #available(macOS 14.0, *) { NSApp.activate() } else { NSApp.activate(ignoringOtherApps: true) }
        window.makeKeyAndOrderFront(nil)
        window.makeFirstResponder(showingChat ? input : (center.code == nil ? myNameField : joinField))
    }

    func refreshAll() {
        // the person who made the code waits on this page until the other Luci says hello
        let pairing = center.code == nil || (center.isCreator && !center.partnerKnown)
        pairView.isHidden = !pairing
        chatView.isHidden = pairing
        if myNameField.stringValue.isEmpty {
            myNameField.stringValue = center.myName.isEmpty ? (NSFullUserName().components(separatedBy: " ").first ?? "") : center.myName
        }
        if let c = center.code, center.isCreator {
            createBtn.isHidden = true
            codeLabel.isHidden = false
            copyBtn.isHidden = false
            codeLabel.stringValue = c
            waitLabel.stringValue = "Send this code to the person you want to chat with. On their Luci: right-click Luci → Chat… → paste it under \"Got a code\" → Join.\n\nWaiting for their Luci to say hi…"
        } else {
            createBtn.isHidden = false
            codeLabel.isHidden = true
            copyBtn.isHidden = true
            waitLabel.stringValue = ""
        }
        refreshHeader()
        reloadMessages()
    }

    func refreshHeader() {
        nameLabel.stringValue = center.partnerKnown ? center.partnerName : "Luci Chat"
        let (text, color) = center.presence()
        statusLabel.stringValue = text
        dot.layer?.backgroundColor = color.cgColor
        input.placeholderString = center.partnerKnown ? "Message \(center.partnerName)" : "Message"
        window.title = center.partnerKnown ? "Luci Chat · \(center.partnerName)" : "Luci Chat"
    }

    func reloadMessages() {
        let w = scroll.contentSize.width
        messages.entries = center.entries
        messages.partner = center.partnerName
        let h = messages.relayout(width: w)
        messages.frame = NSRect(x: 0, y: 0, width: w, height: max(h, scroll.contentSize.height))
        messages.needsDisplay = true
        messages.scroll(NSPoint(x: 0, y: max(0, messages.frame.height - scroll.contentSize.height)))
    }

    func windowDidResize(_ notification: Notification) { reloadMessages() }
    func windowDidBecomeKey(_ notification: Notification) { if showingChat { center.unread = 0 } }
    func windowWillClose(_ notification: Notification) {
        DispatchQueue.main.async {
            if !self.window.isVisible { NSApp.setActivationPolicy(.accessory) }
        }
    }

    // MARK: actions

    @objc func sendClicked() {
        let t = input.stringValue
        guard !t.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty else { return }
        input.stringValue = ""
        center.sendText(t)
    }

    @objc func pokeClicked() { center.sendPoke() }
    @objc func heartClicked() { center.sendText("❤️") }

    private func takeName() -> String? {
        let name = myNameField.stringValue.trimmingCharacters(in: .whitespacesAndNewlines)
        if name.isEmpty { errorLabel.stringValue = "Type your name first."; window.makeFirstResponder(myNameField); return nil }
        errorLabel.stringValue = ""
        return String(name.prefix(40))
    }

    @objc func createClicked() {
        guard let name = takeName() else { return }
        _ = center.createCode(name: name)
        refreshAll()
    }

    @objc func copyCode() {
        guard let c = center.code else { return }
        NSPasteboard.general.clearContents()
        NSPasteboard.general.setString(c, forType: .string)
        copyBtn.title = "Copied"
        DispatchQueue.main.asyncAfter(deadline: .now() + 1.5) { self.copyBtn.title = "Copy" }
    }

    @objc func joinClicked() {
        guard let name = takeName() else { return }
        if !center.join(code: joinField.stringValue, name: name) {
            errorLabel.stringValue = "That code doesn't look right: it has 16 letters and numbers."
            return
        }
        joinField.stringValue = ""
        refreshAll()
        window.makeFirstResponder(input)
    }

    @objc func changeName() {
        let a = NSAlert()
        a.messageText = "Your name"
        a.informativeText = "This is the name the other Luci shows."
        let f = NSTextField(frame: NSRect(x: 0, y: 0, width: 240, height: 24))
        f.stringValue = center.myName
        a.accessoryView = f
        a.addButton(withTitle: "Save")
        a.addButton(withTitle: "Cancel")
        a.window.initialFirstResponder = f
        a.beginSheetModal(for: window) { r in
            let n = f.stringValue.trimmingCharacters(in: .whitespacesAndNewlines)
            if r == .alertFirstButtonReturn && !n.isEmpty { self.center.myName = String(n.prefix(40)); self.myNameField.stringValue = n }
        }
    }

    @objc func showCode() {
        let a = NSAlert()
        a.messageText = "Your pairing code"
        a.informativeText = (center.code ?? "-") + "\n\nAnyone with this code can read and send notes on this link, so only share it with your person."
        a.addButton(withTitle: "Copy")
        a.addButton(withTitle: "Close")
        a.beginSheetModal(for: window) { r in if r == .alertFirstButtonReturn { self.copyCode() } }
    }

    @objc func unlink() {
        let a = NSAlert()
        a.messageText = "Unlink from \(center.partnerName)?"
        a.informativeText = "This deletes the chat history on this computer. To chat again you'll need a new pairing code."
        a.addButton(withTitle: "Unlink")
        a.addButton(withTitle: "Cancel")
        a.buttons.first?.hasDestructiveAction = true
        a.beginSheetModal(for: window) { r in if r == .alertFirstButtonReturn { self.center.unpair() } }
    }
}

/// The conversation: bubbles drawn by hand so they look the same on every macOS version.
final class MessagesView: NSView {
    var entries: [ChatEntry] = []
    var partner = ""
    var onRetry: ((String) -> Void)?

    private struct Item { var rect: NSRect; var text: NSAttributedString; var style: Int; var id: String }
    // style: 0 mine, 1 theirs, 2 info pill, 3 time stamp, 4 status under my note
    private var items: [Item] = []

    static let mineColor = NSColor(srgbRed: 0.31, green: 0.64, blue: 0.89, alpha: 1)       // Luci blue
    static let theirsColor = NSColor(srgbRed: 1.0, green: 0.85, blue: 0.92, alpha: 1)      // soft pink
    static let theirsText = NSColor(srgbRed: 0.25, green: 0.13, blue: 0.2, alpha: 1)

    override var isFlipped: Bool { true }

    private func small(_ s: String, _ color: NSColor = .secondaryLabelColor) -> NSAttributedString {
        NSAttributedString(string: s, attributes: [.font: NSFont.systemFont(ofSize: 11), .foregroundColor: color])
    }

    private func size(_ s: NSAttributedString, _ maxW: CGFloat) -> NSSize {
        let r = s.boundingRect(with: NSSize(width: maxW, height: 1e6), options: [.usesLineFragmentOrigin, .usesFontLeading])
        return NSSize(width: ceil(r.width), height: ceil(r.height))
    }

    static func stamp(_ ts: Double) -> String {
        let date = Date(timeIntervalSince1970: ts)
        let f = DateFormatter()
        let cal = Calendar.current
        if cal.isDateInToday(date) { f.dateFormat = "'Today' h:mm a" }
        else if cal.isDateInYesterday(date) { f.dateFormat = "'Yesterday' h:mm a" }
        else { f.dateFormat = "EEE d MMM, h:mm a" }
        return f.string(from: date)
    }

    func relayout(width: CGFloat) -> CGFloat {
        items = []
        var y: CGFloat = 14
        if entries.isEmpty {
            let s = small("No notes yet. Say hi! Luci will carry it over 💌")
            let z = size(s, width - 40)
            items.append(Item(rect: NSRect(x: (width - z.width) / 2, y: 40, width: z.width, height: z.height), text: s, style: 3, id: ""))
            return 80
        }
        let maxW = max(140, width * 0.72)
        let font = NSFont.systemFont(ofSize: 13.5)
        var prevTs = 0.0
        var prevMine: Bool? = nil
        for e in entries {
            if e.ts - prevTs > 900 {
                let s = small(MessagesView.stamp(e.ts))
                let z = size(s, width)
                if y > 14 { y += 6 }
                items.append(Item(rect: NSRect(x: (width - z.width) / 2, y: y, width: z.width, height: z.height), text: s, style: 3, id: ""))
                y += z.height + 8
                prevMine = nil
            }
            prevTs = e.ts
            if e.kind != "msg" {
                let s = small(e.text, .labelColor)
                let z = size(s, width - 60)
                let r = NSRect(x: (width - z.width - 20) / 2, y: y + 2, width: z.width + 20, height: z.height + 8)
                items.append(Item(rect: r, text: s, style: 2, id: e.id))
                y = r.maxY + 8
                prevMine = nil
            } else {
                if let pm = prevMine, pm != e.mine { y += 6 }
                let s = NSAttributedString(string: e.text, attributes: [.font: font, .foregroundColor: e.mine ? NSColor.white : MessagesView.theirsText])
                let z = size(s, maxW - 24)
                let bw = z.width + 24, bh = z.height + 14
                let r = NSRect(x: e.mine ? width - 12 - bw : 12, y: y, width: bw, height: bh)
                items.append(Item(rect: r, text: s, style: e.mine ? 0 : 1, id: e.id))
                y = r.maxY + 3
                prevMine = e.mine
            }
            if e.mine && (e.sending == true || e.failed == true) {
                let s = small(e.failed == true ? "Not delivered · click to retry" : "Sending…",
                              e.failed == true ? .systemRed : .secondaryLabelColor)
                let z = size(s, width)
                items.append(Item(rect: NSRect(x: width - 14 - z.width, y: y, width: z.width, height: z.height), text: s, style: 4, id: e.id))
                y += z.height + 4
            }
        }
        return y + 12
    }

    override func draw(_ dirtyRect: NSRect) {
        for it in items where it.rect.intersects(dirtyRect.insetBy(dx: -4, dy: -4)) {
            switch it.style {
            case 0, 1:
                let path = NSBezierPath(roundedRect: it.rect, xRadius: min(16, it.rect.height / 2), yRadius: min(16, it.rect.height / 2))
                (it.style == 0 ? MessagesView.mineColor : MessagesView.theirsColor).setFill()
                path.fill()
                it.text.draw(with: it.rect.insetBy(dx: 12, dy: 7), options: [.usesLineFragmentOrigin, .usesFontLeading])
            case 2:
                NSColor(white: 0.5, alpha: 0.13).setFill()
                NSBezierPath(roundedRect: it.rect, xRadius: it.rect.height / 2, yRadius: it.rect.height / 2).fill()
                it.text.draw(with: it.rect.insetBy(dx: 10, dy: 4), options: [.usesLineFragmentOrigin, .usesFontLeading])
            default:
                it.text.draw(with: it.rect, options: [.usesLineFragmentOrigin, .usesFontLeading])
            }
        }
    }

    override func mouseDown(with event: NSEvent) {
        let p = convert(event.locationInWindow, from: nil)
        if let it = items.first(where: { $0.style == 4 && $0.rect.insetBy(dx: -4, dy: -3).contains(p) }) { onRetry?(it.id) }
    }

    private var copyText = ""
    override func menu(for event: NSEvent) -> NSMenu? {
        let p = convert(event.locationInWindow, from: nil)
        guard let it = items.first(where: { $0.style <= 1 && $0.rect.contains(p) }) else { return nil }
        copyText = it.text.string
        let m = NSMenu()
        let c = NSMenuItem(title: "Copy", action: #selector(copyBubble), keyEquivalent: "")
        c.target = self
        m.addItem(c)
        return m
    }

    @objc func copyBubble() {
        NSPasteboard.general.clearContents()
        NSPasteboard.general.setString(copyText, forType: .string)
    }
}

// MARK: - Speech bubble above Luci's head

final class BubbleView: NSView {
    var text = NSAttributedString()
    var tailX: CGFloat = 40
    var onClick: (() -> Void)?

    override func draw(_ dirtyRect: NSRect) {
        let body = NSRect(x: 1, y: 9, width: bounds.width - 2, height: bounds.height - 10)
        let path = NSBezierPath(roundedRect: body, xRadius: 10, yRadius: 10)
        let tx = min(max(tailX, 16), bounds.width - 16)
        let tail = NSBezierPath()
        tail.move(to: NSPoint(x: tx - 7, y: 10))
        tail.line(to: NSPoint(x: tx, y: 1))
        tail.line(to: NSPoint(x: tx + 7, y: 10))
        tail.close()
        path.append(tail)
        NSColor.white.setFill()
        path.fill()
        NSColor(srgbRed: 0.18, green: 0.35, blue: 0.48, alpha: 1).setStroke()
        path.lineWidth = 1.5
        path.stroke()
        NSColor.white.setFill()
        NSRect(x: tx - 6, y: 9.5, width: 12, height: 2).fill()   // hide the seam above the tail
        text.draw(with: body.insetBy(dx: 10, dy: 7), options: [.usesLineFragmentOrigin, .usesFontLeading])
    }

    override func acceptsFirstMouse(for event: NSEvent?) -> Bool { true }
    override func mouseDown(with event: NSEvent) { onClick?() }
}

final class BubblePanel: NSPanel {
    let view = BubbleView()

    init() {
        super.init(contentRect: .zero, styleMask: [.borderless, .nonactivatingPanel], backing: .buffered, defer: false)
        isOpaque = false
        backgroundColor = .clear
        hasShadow = true
        level = .floating
        hidesOnDeactivate = false
        collectionBehavior = [.canJoinAllSpaces, .stationary, .ignoresCycle, .fullScreenNone]
        contentView = view
    }

    /// returns the size the bubble needs
    func set(title: String, body: String, hint: String) -> NSSize {
        let s = NSMutableAttributedString()
        let dark = NSColor(srgbRed: 0.15, green: 0.2, blue: 0.27, alpha: 1)
        if !title.isEmpty {
            s.append(NSAttributedString(string: title + "\n", attributes: [.font: NSFont.boldSystemFont(ofSize: 12), .foregroundColor: dark]))
        }
        s.append(NSAttributedString(string: body, attributes: [.font: NSFont.systemFont(ofSize: 13), .foregroundColor: dark]))
        if !hint.isEmpty {
            s.append(NSAttributedString(string: "\n" + hint, attributes: [.font: NSFont.systemFont(ofSize: 10), .foregroundColor: NSColor.gray]))
        }
        view.text = s
        let r = s.boundingRect(with: NSSize(width: 220, height: 1e6), options: [.usesLineFragmentOrigin, .usesFontLeading])
        view.needsDisplay = true
        return NSSize(width: max(90, ceil(r.width) + 22), height: ceil(r.height) + 24)
    }
}

/// A tiny pixel-art envelope with a heart seal, for Luci to carry.
func makeEnvelope() -> NSImage {
    let rows = [
        "OOOOOOOOOOOOOO",
        "OFWWWWWWWWWWFO",
        "OWFFWWWWWWFFWO",
        "OWWWFWWWWFWWWO",
        "OWWWWFHHFWWWWO",
        "OWWWWHHHHWWWWO",
        "OWWWWWHHWWWWWO",
        "OWWWWWWWWWWWWO",
        "OWWWWWWWWWWWWO",
        "OOOOOOOOOOOOOO",
    ]
    let colors: [Character: NSColor] = [
        "O": NSColor(srgbRed: 0.18, green: 0.35, blue: 0.48, alpha: 1),
        "W": NSColor(srgbRed: 1.0, green: 0.98, blue: 0.94, alpha: 1),
        "F": NSColor(srgbRed: 0.82, green: 0.76, blue: 0.70, alpha: 1),
        "H": NSColor(srgbRed: 1.0, green: 0.33, blue: 0.53, alpha: 1),
    ]
    let k: CGFloat = 8
    let w = CGFloat(rows[0].count), h = CGFloat(rows.count)
    return NSImage(size: NSSize(width: w * k, height: w * k), flipped: true) { _ in
        let top = (w - h) * k / 2          // centred in a square
        for (y, row) in rows.enumerated() {
            for (x, ch) in row.enumerated() {
                guard let c = colors[ch] else { continue }
                c.setFill()
                NSRect(x: CGFloat(x) * k, y: top + CGFloat(y) * k, width: k, height: k).fill()
            }
        }
        return true
    }
}
