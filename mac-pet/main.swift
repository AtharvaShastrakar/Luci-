// Luci — a penguin desktop pet for macOS.
//
// A borderless, transparent, always-on-top panel that never takes focus. The mouse
// only "sees" the penguin's own pixels; everywhere else clicks go straight through to
// the apps underneath. It walks along the top of the Dock, on every Space, and stays
// out of full-screen apps. Control it from its menu-bar icon or by right-clicking it.
//
// Build with ./build-mac.sh (needs only the Xcode command line tools).

import AppKit
import Carbon

// MARK: - Sprite sheet layout (mirrors sprites/penguin_spritesheet.json)

let CELL = 56
let FEET_ROW: CGFloat = 54          // pixel row inside a cell where the feet meet the ground
let JUMP_ROW = 5
// The jump frames have the hop height painted in; real physics moves the window instead,
// so this offset is cancelled out when positioning.
let JUMP_BAKED_DY: [CGFloat] = [0, -5, -11, -13, -10, -4, 0, 0]

struct AnimDef { let name: String; let row: Int; let count: Int; let fps: Double; let loop: Bool; let loopStart: Int }
let DEFS: [AnimDef] = [
    AnimDef(name: "idle",    row: 0, count: 8, fps: 6,  loop: true,  loopStart: 0),
    AnimDef(name: "walk",    row: 1, count: 8, fps: 10, loop: true,  loopStart: 0),
    AnimDef(name: "run",     row: 2, count: 6, fps: 14, loop: true,  loopStart: 0),
    AnimDef(name: "sit",     row: 3, count: 8, fps: 6,  loop: true,  loopStart: 4),
    AnimDef(name: "sleep",   row: 4, count: 6, fps: 3,  loop: true,  loopStart: 0),
    AnimDef(name: "jump",    row: 5, count: 8, fps: 12, loop: false, loopStart: 0),
    AnimDef(name: "play",    row: 6, count: 8, fps: 9,  loop: true,  loopStart: 0),
    AnimDef(name: "stretch", row: 7, count: 8, fps: 7,  loop: false, loopStart: 0),
]
func def(_ name: String) -> AnimDef { DEFS.first { $0.name == name } ?? DEFS[0] }

enum Mode { case idle, walk, run, sit, sleep, play, stretch, chase, air, drag, fetch, mail }

// MARK: - Sprite sheet

final class Sheet {
    let image: CGImage
    let pixels: [UInt8]   // RGBA, premultiplied, row 0 = top
    let width: Int
    var frames: [[CGImage]] = []

    init?(url: URL) {
        guard let src = CGImageSourceCreateWithURL(url as CFURL, nil),
              let raw = CGImageSourceCreateImageAtIndex(src, 0, nil) else { return nil }
        let w = raw.width, h = raw.height
        let cs = CGColorSpace(name: CGColorSpace.sRGB)!
        var buf = [UInt8](repeating: 0, count: w * h * 4)
        let info = CGImageAlphaInfo.premultipliedLast.rawValue
        buf.withUnsafeMutableBytes { p in
            let ctx = CGContext(data: p.baseAddress, width: w, height: h, bitsPerComponent: 8,
                                bytesPerRow: w * 4, space: cs, bitmapInfo: info)!
            ctx.draw(raw, in: CGRect(x: 0, y: 0, width: w, height: h))
        }
        // Jumps are real physics, so drop the ground shadow painted into those frames.
        for y in (JUMP_ROW * CELL)..<min(h, (JUMP_ROW + 1) * CELL) {
            for x in 0..<w {
                let i = (y * w + x) * 4
                if buf[i + 3] > 0 && buf[i + 3] < 90 { buf[i] = 0; buf[i + 1] = 0; buf[i + 2] = 0; buf[i + 3] = 0 }
            }
        }
        let provider = CGDataProvider(data: Data(buf) as CFData)!
        image = CGImage(width: w, height: h, bitsPerComponent: 8, bitsPerPixel: 32, bytesPerRow: w * 4,
                        space: cs, bitmapInfo: CGBitmapInfo(rawValue: info), provider: provider,
                        decode: nil, shouldInterpolate: false, intent: .defaultIntent)!
        pixels = buf
        width = w
        for d in DEFS {
            var row: [CGImage] = []
            for f in 0..<d.count {
                row.append(image.cropping(to: CGRect(x: f * CELL, y: d.row * CELL, width: CELL, height: CELL))!)
            }
            frames.append(row)
        }
    }

    func alpha(row: Int, frame: Int, x: Int, y: Int) -> UInt8 {
        guard x >= 0, y >= 0, x < CELL, y < CELL else { return 0 }
        return pixels[(((row * CELL + y) * width) + frame * CELL + x) * 4 + 3]
    }
}

// MARK: - Window + view

final class PetPanel: NSPanel {
    override var canBecomeKey: Bool { false }
    override var canBecomeMain: Bool { false }
}

final class PetView: NSView {
    weak var pet: Pet?
    var image: CGImage?
    var mirrored = false

    override func draw(_ dirtyRect: NSRect) {
        guard let ctx = NSGraphicsContext.current?.cgContext else { return }
        ctx.clear(bounds)
        guard let img = image else { return }
        ctx.interpolationQuality = .none
        if mirrored { ctx.translateBy(x: bounds.width, y: 0); ctx.scaleBy(x: -1, y: 1) }
        ctx.draw(img, in: bounds)
    }
    override func acceptsFirstMouse(for event: NSEvent?) -> Bool { true }
    override func mouseDown(with event: NSEvent) { pet?.mouseDown() }
    override func mouseDragged(with event: NSEvent) { pet?.mouseDragged() }
    override func mouseUp(with event: NSEvent) { pet?.mouseUp(clickCount: event.clickCount) }
    override func rightMouseDown(with event: NSEvent) { pet?.showMenu(event, in: self) }
}

// MARK: - The pet

final class Pet: NSObject {
    let sheet: Sheet
    let panel: PetPanel
    let view: PetView
    var statusItem: NSStatusItem!
    let menu = NSMenu()
    var chaseItem: NSMenuItem!, loginItem: NSMenuItem!
    var sizeItems: [NSMenuItem] = []

    // Positions use a top-left-origin global space (y grows downward) so the physics reads
    // naturally; converted to Cocoa's bottom-left space only when moving the window.
    var fx: CGFloat = 0, fy: CGFloat = 0, vx: CGFloat = 0, vy: CGFloat = 0
    var dir: CGFloat = 1
    var mode: Mode = .idle
    var phase = 0
    var modeT = 0.0, modeDur = 0.0, energy = 0.85
    var targetX: CGFloat? = nil
    var afterAir: Mode = .idle
    var jumpRefV: CGFloat = 0, jumpCooldown = 0.0, chaseUntil = 0.0, playOverride = 0.0
    var sleepingBecauseAway = false, hardLanding = false

    var animName = "idle", animIntro: [Int] = [], animLoop: [Int] = [0]
    var animFps = 6.0, animT = 0.0, animDone = false, forcedFrame = -1

    var cursor = CGPoint.zero, lastCursor = CGPoint.zero
    var mouseSpeed: CGFloat = 0, lastMouseMove = 0.0
    var pressing = false, dragging = false, pressPos = CGPoint.zero
    var grabDX: CGFloat = 0, grabDY: CGFloat = 0, dragVX: CGFloat = 0, dragVY: CGFloat = 0
    var clickTimes: [Double] = []
    var pendingClickAt: Double? = nil

    var finder: FinderController?
    var chat: ChatCenter!
    var chatItem: NSMenuItem!
    var searching = false

    var lastKey = "", lastOrigin = CGPoint(x: -1e9, y: -1e9)
    var curRow = 0, curFrame = 0
    var start = Date(), lastT = 0.0
    var timer: Timer?

    var chaseEnabled = UserDefaults.standard.object(forKey: "chase") as? Bool ?? true
    var scale: CGFloat = CGFloat(UserDefaults.standard.object(forKey: "scale") as? Double ?? 2)

    var walkSpeed: CGFloat { 24 * scale }
    var runSpeed: CGFloat { 85 * scale }
    var gravity: CGFloat { 950 * scale }
    var now: Double { Date().timeIntervalSince(start) }

    init(sheet: Sheet) {
        self.sheet = sheet
        let sz = CGFloat(CELL) * scale
        panel = PetPanel(contentRect: NSRect(x: 0, y: 0, width: sz, height: sz),
                         styleMask: [.borderless, .nonactivatingPanel], backing: .buffered, defer: false)
        view = PetView(frame: NSRect(x: 0, y: 0, width: sz, height: sz))
        super.init()
        panel.isOpaque = false
        panel.backgroundColor = .clear
        panel.hasShadow = false
        panel.level = .floating
        panel.hidesOnDeactivate = false
        panel.isMovable = false
        // every desktop Space, never in Mission Control / Cmd-Tab, kept out of full-screen apps
        panel.collectionBehavior = [.canJoinAllSpaces, .stationary, .ignoresCycle, .fullScreenNone]
        view.pet = self
        panel.contentView = view

        buildMenu()

        // entrance: drop in from the top of the main screen and land on the Dock
        let work = Pet.flipped(NSScreen.main?.visibleFrame ?? NSScreen.screens[0].visibleFrame)
        fx = work.minX + work.width * CGFloat(0.25 + Double.random(in: 0...0.5))
        fy = work.minY + CGFloat(CELL) * scale
        startAir(0, 0, after: .stretch)

        render(force: true)
        panel.orderFrontRegardless()

        lastT = now
        cursor = mouseLocation(); lastCursor = cursor
        let t = Timer(timeInterval: 1.0 / 60.0, target: self, selector: #selector(tick), userInfo: nil, repeats: true)
        RunLoop.main.add(t, forMode: .common)   // keeps running while menus are open
        timer = t
    }

    // MARK: coordinates

    static var primaryHeight: CGFloat { NSScreen.screens.first?.frame.maxY ?? 1000 }

    /// Cocoa rect (bottom-left origin) -> top-left-origin rect
    static func flipped(_ r: NSRect) -> CGRect {
        CGRect(x: r.minX, y: primaryHeight - r.maxY, width: r.width, height: r.height)
    }

    func mouseLocation() -> CGPoint {
        let m = NSEvent.mouseLocation
        return CGPoint(x: m.x, y: Pet.primaryHeight - m.y)
    }

    func screen(at p: CGPoint) -> NSScreen {
        let screens = NSScreen.screens
        if let s = screens.first(where: { Pet.flipped($0.frame).contains(p) }) { return s }
        // nearest screen
        return screens.min(by: { dist(p, Pet.flipped($0.frame)) < dist(p, Pet.flipped($1.frame)) }) ?? screens[0]
    }

    func dist(_ p: CGPoint, _ r: CGRect) -> CGFloat {
        let dx = max(r.minX - p.x, 0, p.x - r.maxX), dy = max(r.minY - p.y, 0, p.y - r.maxY)
        return hypot(dx, dy)
    }

    var bodyPoint: CGPoint { CGPoint(x: fx, y: fy - 20 * scale) }

    /// walkable strip on whichever display the penguin is on (top of the Dock / bottom of screen)
    func area() -> (left: CGFloat, right: CGFloat, ground: CGFloat, work: CGRect) {
        let work = Pet.flipped(screen(at: bodyPoint).visibleFrame)
        let half = 17 * scale
        return (work.minX + half, work.maxX - half, work.maxY, work)
    }

    func cursorOnMyScreen() -> Bool { screen(at: cursor) == screen(at: bodyPoint) }

    // MARK: animation player

    func setAnim(_ name: String) {
        let d = def(name)
        if !d.loop { setAnimSeq(name, Array(0..<d.count), [], d.fps) }
        else { setAnimSeq(name, Array(0..<d.loopStart), Array(d.loopStart..<d.count), d.fps) }
    }
    func setAnimIf(_ name: String) { if animName != name || forcedFrame >= 0 { setAnim(name) } }
    func setAnimSeq(_ name: String, _ intro: [Int], _ loop: [Int], _ fps: Double) {
        animName = name; animIntro = intro; animLoop = loop; animFps = fps
        animT = 0; animDone = false; forcedFrame = -1
    }
    func currentFrame() -> Int {
        if forcedFrame >= 0 { return forcedFrame }
        let idx = Int(animT * animFps)
        if idx < animIntro.count { return animIntro[idx] }
        if animLoop.isEmpty { animDone = true; return animIntro.last ?? 0 }
        return animLoop[(idx - animIntro.count) % animLoop.count]
    }

    // MARK: main loop

    @objc func tick() {
        let t = now
        let dt = min(0.05, t - lastT)
        lastT = t

        cursor = mouseLocation()
        let d = hypot(cursor.x - lastCursor.x, cursor.y - lastCursor.y)
        if d > 0.5 { lastMouseMove = t }
        mouseSpeed = mouseSpeed * 0.85 + (dt > 0 ? d / CGFloat(dt) : 0) * 0.15
        lastCursor = cursor

        // a single click waits out the double-click time, so a double-click can open the finder
        if let p = pendingClickAt, t >= p { pendingClickAt = nil; clicked() }
        if !mailQueue.isEmpty && canStartMail { startMail(incoming: true) }

        animT += dt; modeT += dt; jumpCooldown -= dt
        step(dt, t)
        render(force: false)
        updateClickThrough()
    }

    func step(_ dt: Double, _ now: Double) {
        let a = area()
        let fdt = CGFloat(dt)
        if mode != .air && mode != .drag && mode != .mail {
            // stay glued to the Dock even if it moves, hides, or the display changes
            if fy < a.ground - 2 { startAir(0, 0, after: mode == .sleep ? .idle : mode); return }
            fy = a.ground
            fx = min(max(fx, a.left), a.right)
        }

        switch mode {
        case .idle:
            if chaseEnabled && cursorOnMyScreen() && mouseSpeed > 900 && abs(cursor.x - fx) < 130 * scale
                && energy > 0.3 && Double.random(in: 0..<1) < dt * 1.2 { enter(.chase); break }
            if modeT > modeDur { chooseNext(now) }

        case .walk, .run:
            let speed = mode == .run ? runSpeed : walkSpeed
            let tx = targetX ?? fx
            let dx = tx - fx
            dir = dx >= 0 ? 1 : -1
            fx += dir * min(abs(dx), speed * fdt)
            energy -= dt * (mode == .run ? 0.03 : 0.006)
            let blocked = (fx <= a.left + 0.5 && dir < 0) || (fx >= a.right - 0.5 && dir > 0)
            if abs(tx - fx) < 1 || blocked || modeT > 14 {
                if mode == .run && Double.random(in: 0..<1) < 0.4 { enter(.sit) }
                else if Double.random(in: 0..<1) < 0.25 { enter(.sit) }
                else { enter(.idle) }
            }

        case .sit:
            if finder != nil && phase == 0 { modeT = 0 }   // keeps you company while you search
            if phase == 0 && modeT > modeDur {
                if energy < 0.3 && Double.random(in: 0..<1) < 0.7 { enterSleep(alreadySitting: true, away: false); break }
                phase = 1
                setAnimSeq("sit", [3, 2, 1, 0], [], 8)
            } else if phase == 1 && animDone { enter(.idle) }
            energy = min(1, energy + dt * 0.004)

        case .sleep:
            if phase == 0 && animDone { phase = 1; modeT = 0; setAnim("sleep") }
            else if phase == 1 {
                energy = min(1, energy + dt * 0.03)
                let userBack = sleepingBecauseAway && now - lastMouseMove < 0.5
                if (!sleepingBecauseAway && modeT > modeDur) || (userBack && modeT > 2) {
                    phase = 2
                    setAnimSeq("sit", [3, 2, 1, 0], [], 6)
                }
            } else if phase == 2 && animDone { enter(.stretch) }

        case .play:
            energy -= dt * 0.015
            if searching { modeT = 0 }                     // rummaging until results arrive
            if modeT > modeDur { enter(Double.random(in: 0..<1) < 0.3 || finder != nil ? .sit : .idle) }

        case .stretch:
            if animDone { enter(.idle) }

        case .chase:
            stepChase(dt, now, a.left, a.right, a.ground)

        case .air:
            stepAir(dt, a.left, a.right, a.ground, a.work)

        case .fetch:
            stepFetch(fdt, now, a.left, a.right, a.ground)

        case .mail:
            stepMail(fdt, now)

        case .drag:
            let nfx = cursor.x + grabDX, nfy = cursor.y + grabDY
            if dt > 0 {
                dragVX = dragVX * 0.6 + (nfx - fx) / fdt * 0.4
                dragVY = dragVY * 0.6 + (nfy - fy) / fdt * 0.4
            }
            fx = nfx; fy = nfy
            if abs(dragVX) > 30 { dir = dragVX > 0 ? 1 : -1 }
            // dangle: wide eyes, flippers up; cheers when shaken about
            forcedFrame = abs(dragVX) + abs(dragVY) > 750 * scale ? 3 : 2
            animName = "jump"
        }
        energy = max(0, min(1, energy))
    }

    func stepChase(_ dt: Double, _ now: Double, _ L: CGFloat, _ R: CGFloat, _ ground: CGFloat) {
        if !chaseEnabled || !cursorOnMyScreen() || now > chaseUntil || now - lastMouseMove > 5 || energy < 0.08 {
            enter(energy < 0.25 ? .sit : .idle); return
        }
        energy -= dt * 0.02
        let dx = cursor.x - fx
        let h = ground - cursor.y          // cursor height above the Dock
        let head = 40 * scale              // top of the head above the feet
        if abs(dx) > 16 * scale {
            dir = dx > 0 ? 1 : -1
            let far = abs(dx) > 110 * scale
            setAnimIf(far ? "run" : "walk")
            fx += dir * min(abs(dx), (far ? runSpeed : walkSpeed * 1.4) * CGFloat(dt))
            fx = min(max(fx, L), R)
        } else if h > head && h < head + 120 * scale && jumpCooldown <= 0 {
            // the cursor is just out of reach — pounce!
            let height = max(14 * scale, min(120 * scale, h - head + 10 * scale))
            let v = sqrt(2 * gravity * height)
            jumpCooldown = 1.1
            startJump(dx / (v / gravity) * 0.8, height: height, after: .chase)
        } else if h <= head + 6 * scale {
            setAnimIf("play")               // batting at the cursor
        } else {
            setAnimIf("idle")               // cursor too high: just watch it
        }
    }

    func stepAir(_ dt: Double, _ L: CGFloat, _ R: CGFloat, _ ground: CGFloat, _ work: CGRect) {
        let fdt = CGFloat(dt)
        if phase == 0 {
            forcedFrame = 0                  // crouch
            if modeT > 0.09 { phase = 1; vy = -jumpRefV; modeT = 0 }
            return
        }
        if phase == 1 {
            vy += gravity * fdt
            fx += vx * fdt
            fy += vy * fdt
            if fx < L { fx = L; vx = abs(vx) * 0.5 }
            if fx > R { fx = R; vx = -abs(vx) * 0.5 }
            if fy - 44 * scale < work.minY { fy = work.minY + 44 * scale; if vy < 0 { vy = 0 } }
            if abs(vx) > 40 { dir = vx > 0 ? 1 : -1 }

            let r = max(1, jumpRefV)
            if vy < -0.45 * r { forcedFrame = 1 }
            else if vy < -0.12 * r { forcedFrame = 2 }
            else if vy < 0.12 * r { forcedFrame = 3 }
            else if vy < 0.5 * r { forcedFrame = 4 }
            else { forcedFrame = 5 }

            if fetchGrabPending && vy >= 0 {
                fetchGrabPending = false
                carrying = true                 // got it!
                forcedFrame = 3
            }

            if fy >= ground && vy > 0 {
                hardLanding = vy > 900 * scale
                fy = ground; vy = 0; vx = 0
                phase = 2; modeT = 0
            }
            return
        }
        // phase 2: landing squash, then recover
        let squash = hardLanding ? 0.35 : 0.1
        forcedFrame = modeT < squash ? 6 : 7
        if modeT > squash + 0.12 {
            var next = afterAir
            if hardLanding && next == .idle { next = .stretch }   // shake it off
            enter(next)
        }
    }

    // MARK: mode changes

    func enter(_ m: Mode) {
        // anything that interrupts a fetch (a click, being dragged...) still delivers the file
        if fetchURL != nil && m != .fetch { finishFetch(thenCelebrate: false) }
        if mailActive && m != .mail { finishMail() }
        mode = m; phase = 0; modeT = 0; forcedFrame = -1
        switch m {
        case .idle:
            setAnim("idle"); modeDur = Double.random(in: 1.5...4.5)
        case .walk, .run:
            let a = area()
            if targetX == nil {
                let minDist = (m == .run ? 100 : 30) * scale
                var tx = fx
                for _ in 0..<10 {
                    tx = CGFloat.random(in: a.left...max(a.left + 1, a.right))
                    if abs(tx - fx) > minDist { break }
                }
                targetX = tx
            }
            targetX = min(max(targetX!, a.left), a.right)
            dir = targetX! >= fx ? 1 : -1
            setAnim(m == .run ? "run" : "walk")
        case .sit:
            setAnim("sit"); modeDur = Double.random(in: 3...8)
        case .play:
            setAnim("play")
            modeDur = playOverride > 0 ? playOverride : Double.random(in: 3...6)
            playOverride = 0
        case .stretch:
            setAnim("stretch")
        case .chase:
            if lastT > chaseUntil { chaseUntil = lastT + Double.random(in: 10...20) }
            setAnim("walk")
        case .sleep:
            enterSleep(alreadySitting: false, away: false); return
        case .fetch:
            setAnim("idle")
        case .mail:
            setAnim("run")
        case .air, .drag:
            break
        }
        if m != .walk && m != .run { targetX = nil }
    }

    func enterSleep(alreadySitting: Bool, away: Bool) {
        mode = .sleep; modeT = 0; forcedFrame = -1
        sleepingBecauseAway = away
        modeDur = Double.random(in: 15...40)
        if alreadySitting { phase = 1; setAnim("sleep") }
        else { phase = 0; setAnimSeq("sit", [0, 1, 2, 3], [], 6) }
    }

    func startJump(_ vxStart: CGFloat, height: CGFloat, after: Mode) {
        jumpRefV = sqrt(2 * gravity * height)
        vx = vxStart; afterAir = after
        mode = .air; phase = 0; modeT = 0
        animName = "jump"; forcedFrame = 0
    }

    /// falling or thrown — no crouch
    func startAir(_ vxStart: CGFloat, _ vyStart: CGFloat, after: Mode) {
        jumpRefV = 260 * scale
        vx = vxStart; vy = vyStart; afterAir = after
        mode = .air; phase = 1; modeT = 0
        animName = "jump"; forcedFrame = 4
    }

    func chooseNext(_ now: Double) {
        if finder != nil { enter(.sit); return }
        let away = now - lastMouseMove > 120
        if away && Double.random(in: 0..<1) < 0.7 { enterSleep(alreadySitting: false, away: true); return }
        if energy < 0.18 {
            if Double.random(in: 0..<1) < 0.75 { enterSleep(alreadySitting: false, away: false) } else { enter(.sit) }
            return
        }
        let e = energy
        let chaseOk = chaseEnabled && cursorOnMyScreen() && now - lastMouseMove < 3
        let w: [Double] = [30, 10 * e, 14, 6 * (1 - e), 10 * e, 6, 10, 6 * e, chaseOk ? 14 * e : 0]
        var pick = Double.random(in: 0..<w.reduce(0, +))
        var k = 0
        while k < w.count - 1 { if pick < w[k] { break }; pick -= w[k]; k += 1 }
        switch k {
        case 0: enter(.walk)
        case 1: enter(.run)
        case 2: enter(.sit)
        case 3: enterSleep(alreadySitting: false, away: false)
        case 4: enter(.play)
        case 5: enter(.stretch)
        case 6: enter(.idle)
        case 7: startJump(CGFloat.random(in: -60...60) * scale, height: CGFloat.random(in: 16...30) * scale, after: .idle)
        default: enter(.chase)
        }
    }

    // MARK: clicks & dragging

    func mouseDown() { pressing = true; dragging = false; pressPos = mouseLocation() }

    func mouseDragged() {
        let p = mouseLocation()
        if pressing && !dragging && hypot(p.x - pressPos.x, p.y - pressPos.y) > 5 {
            dragging = true
            grabDX = fx - pressPos.x; grabDY = fy - pressPos.y
            dragVX = 0; dragVY = 0
            mode = .drag; phase = 0; modeT = 0
            animName = "jump"; forcedFrame = 2
        }
    }

    func mouseUp(clickCount: Int) {
        if dragging {
            // let go: it gets thrown with the speed of your flick
            let m = 800 * scale
            startAir(max(-m, min(m, dragVX)), max(-m, min(m, dragVY)), after: .idle)
        } else if pressing {
            rawClick(isDouble: clickCount == 2)
        }
        pressing = false; dragging = false
    }

    var lastClickAt = -10.0
    var lastClickPos = CGPoint.zero

    func rawClick(isDouble clickCountSaysDouble: Bool) {
        let t = now
        // Count double-clicks ourselves too: the window toggles click-through between clicks,
        // which can stop macOS from pairing the two clicks.
        let p = mouseLocation()
        let isDouble = clickCountSaysDouble ||
            (t - lastClickAt <= NSEvent.doubleClickInterval && hypot(p.x - lastClickPos.x, p.y - lastClickPos.y) < 8 * scale)
        lastClickAt = isDouble ? -10 : t      // a third click starts a new pair
        lastClickPos = p
        clickTimes.append(t)
        clickTimes.removeAll { t - $0 > 2 }
        if clickTimes.count >= 5 && !busy {
            // too many pokes: it runs off somewhere quieter
            clickTimes.removeAll()
            pendingClickAt = nil
            let a = area()
            let span = a.right - a.left
            targetX = fx - a.left > a.right - fx ? a.left + span * 0.1 * CGFloat.random(in: 0...1)
                                                 : a.right - span * 0.1 * CGFloat.random(in: 0...1)
            startJump(0, height: 12 * scale, after: .run)
            return
        }
        if isDouble { pendingClickAt = nil; openFinder(); return }
        pendingClickAt = t + NSEvent.doubleClickInterval
    }

    func clicked() {
        if mode == .air || mode == .drag { return }
        if mode == .sleep { startJump(0, height: 26 * scale, after: .stretch); return }   // startled awake
        let r = Double.random(in: 0..<1)
        if r < 0.55 { playOverride = Double.random(in: 1.5...2.5); startJump(0, height: 24 * scale, after: .play) }
        else if r < 0.8 { playOverride = 2.5; enter(.play) }
        else { enter(.stretch) }
        energy = min(1, energy + 0.05)
    }

    // MARK: file finder

    @objc func openFinder() {
        if let f = finder { f.bringToFront(); return }
        let f = FinderController(pet: self)
        finder = f
        f.show(abovePetHead: CGPoint(x: fx, y: fy - 44 * scale), on: screen(at: bodyPoint))
        if !busy { startJump(0, height: 18 * scale, after: .sit) }   // "I'll help!"
    }

    func finderClosed() {
        finder = nil
        searching = false
        if mode == .sit && phase == 0 { modeT = modeDur }            // stand up and carry on
    }

    func searchStarted() {
        searching = true
        if !busy { playOverride = 1; enter(.play) }                   // rummaging
    }

    func finderIdle() { searching = false }

    func searchFinished(count: Int) {
        searching = false
        if busy { return }
        if count > 0 { startJump(0, height: 22 * scale, after: .sit) } // found it!
        else { enter(.sit) }
    }

    func fileOpened() {
        if !busy { startJump(0, height: 26 * scale, after: .idle) }
    }

    // MARK: fetch — run to the Finder window, jump up, grab the file, bring it back, open it

    var fetchURL: URL?
    var fetchStage = 0
    var fetchStart = 0.0
    var fetchHomeX: CGFloat = 0
    var fetchTarget: CGRect?
    var fetchGrabPending = false
    var carrying = false

    lazy var carryPanel: NSPanel = {
        let p = NSPanel(contentRect: .zero, styleMask: [.borderless, .nonactivatingPanel], backing: .buffered, defer: false)
        p.isOpaque = false
        p.backgroundColor = .clear
        p.hasShadow = false
        p.level = .floating
        p.ignoresMouseEvents = true
        p.collectionBehavior = [.canJoinAllSpaces, .stationary, .ignoresCycle, .fullScreenNone]
        let iv = NSImageView()
        iv.imageScaling = .scaleProportionallyUpOrDown
        p.contentView = iv
        return p
    }()

    func fetch(_ url: URL) {
        if fetchURL != nil { finishFetch(thenCelebrate: false) }
        fetchURL = url
        fetchStage = 0
        fetchStart = now
        fetchHomeX = fx
        fetchTarget = nil
        fetchGrabPending = false
        carrying = false
        (carryPanel.contentView as? NSImageView)?.image = NSWorkspace.shared.icon(forFile: url.path)
        NSWorkspace.shared.activateFileViewerSelecting([url])     // the file waits in Finder
        switch mode {
        case .air: afterAir = .fetch                              // mid-hop: go after landing
        case .drag: finishFetch(thenCelebrate: false)             // being held: just open it
        default: enter(.fetch)
        }
    }

    func stepFetch(_ dt: CGFloat, _ now: Double, _ L: CGFloat, _ R: CGFloat, _ ground: CGFloat) {
        if fetchURL == nil { enter(.idle); return }
        if now - fetchStart > 20 { finishFetch(thenCelebrate: true); return }   // never get stuck
        switch fetchStage {
        case 0:   // wait for the Finder window to come up
            setAnimIf("idle")
            if now - fetchStart > 0.45, let r = frontFinderWindow() { fetchTarget = r; fetchStage = 1 }
            else if now - fetchStart > 2.5 { fetchStage = 1 }
        case 1:   // run underneath it
            let tx = min(max(fetchTarget?.midX ?? fx, L), R)
            if abs(tx - fx) > 2 {
                dir = tx > fx ? 1 : -1
                setAnimIf("run")
                fx += dir * min(abs(tx - fx), runSpeed * 1.2 * dt)
            } else {
                // leap so the head reaches the bottom edge of the Finder window
                let reach = fetchTarget.map { ground - $0.maxY } ?? 0
                let height = max(26 * scale, min(reach - 36 * scale, 900 * scale))
                fetchStage = 2
                fetchGrabPending = true
                startJump(0, height: height, after: .fetch)
            }
        case 2:   // landed holding the file: bring it back
            let tx = min(max(fetchHomeX, L), R)
            if abs(tx - fx) > 2 {
                dir = tx > fx ? 1 : -1
                setAnimIf("run")
                fx += dir * min(abs(tx - fx), runSpeed * dt)
            } else {
                fetchStage = 3
                startJump(0, height: 22 * scale, after: .fetch)   // ta-da!
            }
        default:  // present it
            finishFetch(thenCelebrate: true)
        }
    }

    func finishFetch(thenCelebrate: Bool) {
        guard let url = fetchURL else { return }
        fetchURL = nil
        carrying = false
        fetchGrabPending = false
        carryPanel.orderOut(nil)
        if ProcessInfo.processInfo.environment["LUCI_DRYRUN"] == "1" {
            FileHandle.standardError.write("OPEN \(url.path)\n".data(using: .utf8)!)
        } else {
            NSWorkspace.shared.open(url)
        }
        if thenCelebrate { playOverride = 1.5; enter(.play) }
    }

    /// The front-most Finder window, in top-left-origin coordinates (needs no permissions).
    func frontFinderWindow() -> CGRect? {
        guard let finderPID = NSRunningApplication.runningApplications(withBundleIdentifier: "com.apple.finder").first?.processIdentifier,
              let list = CGWindowListCopyWindowInfo([.optionOnScreenOnly, .excludeDesktopElements], kCGNullWindowID) as? [[String: Any]]
        else { return nil }
        for w in list {
            guard (w[kCGWindowOwnerPID as String] as? Int32) == finderPID,
                  (w[kCGWindowLayer as String] as? Int) == 0,
                  let b = w[kCGWindowBounds as String] as? [String: Any],
                  let r = CGRect(dictionaryRepresentation: b as CFDictionary),
                  r.width > 200, r.height > 120 else { continue }
            return r
        }
        return nil
    }

    /// keep the grabbed file's icon in Luci's flippers, just above the head
    func updateCarry() {
        guard carrying else { return }
        let size = 20 * scale
        let top = fy - 44 * scale - size * 0.55
        let frame = NSRect(x: (fx - size / 2).rounded(), y: (Pet.primaryHeight - top - size).rounded(), width: size, height: size)
        if carryPanel.frame != frame { carryPanel.setFrame(frame, display: true) }
        if !carryPanel.isVisible { carryPanel.orderFrontRegardless() }
    }

    // MARK: chat & mail: Luci carries notes off-screen and brings replies back

    var mailActive = false, mailIncoming = false
    var mailStage = 0, mailT = 0.0
    var mailHomeX: CGFloat = 0, mailExitX: CGFloat = 0, mailGround: CGFloat = 0
    var mailL: CGFloat = 0, mailR: CGFloat = 0
    var mailQueue: [(String, String)] = []          // (from, text) waiting to be delivered
    lazy var envelope = makeEnvelope()
    var bubble: BubblePanel?
    var bubbleUntil = 0.0
    var bubbleSize = NSSize.zero

    var canStartMail: Bool {
        !mailActive && fetchURL == nil &&
            [Mode.idle, .walk, .run, .sit, .sleep, .play, .stretch, .chase].contains(mode)
    }

    @objc func openChat() { chat.openWindow() }

    func chatUnreadChanged() {
        guard chat != nil else { return }
        let n = chat.unread
        chatItem.title = (chat.partnerKnown ? "Chat with \(chat.partnerName)" : "Chat…") + (n > 0 ? "  (\(n) new)" : "")
        statusItem.length = n > 0 ? NSStatusItem.variableLength : NSStatusItem.squareLength
        statusItem.button?.imagePosition = .imageLeft
        statusItem.button?.title = n > 0 ? "\(n)" : ""
    }

    func chatMessageArrived(from: String, text: String, quiet: Bool) {
        if quiet {                                  // you're already reading the chat
            if !busy && !mailActive && fetchURL == nil { startJump(0, height: 14 * scale, after: mode == .sleep ? .idle : mode) }
            return
        }
        NSSound(named: "Pop")?.play()
        mailQueue.append((from, text))
        if mailActive && mailIncoming && mailStage < 3 { return }   // already on the way with the earlier one
        if canStartMail { startMail(incoming: true) }
    }

    func chatPoked(by name: String) {
        NSSound(named: "Tink")?.play()
        showBubble(title: "", body: "👉 \(name) poked you!", seconds: 6)
        if !busy && !mailActive && fetchURL == nil { playOverride = 2; startJump(0, height: 46 * scale, after: .play) }
    }

    func chatPokeSent() {
        if !busy && !mailActive && fetchURL == nil { startJump(0, height: 18 * scale, after: .idle) }
    }

    func chatMessageSent() {
        if canStartMail { startMail(incoming: false) }
    }

    func chatPartnerJoined(_ name: String) {
        chatUnreadChanged()
        showBubble(title: "", body: "💕 \(name) is linked with me now!", seconds: 8)
        if !busy && !mailActive && fetchURL == nil { playOverride = 2.5; startJump(0, height: 34 * scale, after: .play) }
    }

    /// sending: run off the nearest screen edge holding the envelope, come back empty-handed.
    /// receiving: pop off-screen, come back holding the envelope, hop, then show the note.
    func startMail(incoming: Bool) {
        let a = area()
        mailActive = true
        mailIncoming = incoming
        mailStage = 0
        mailT = now
        mailHomeX = fx
        mailGround = a.ground
        mailL = a.left; mailR = a.right
        let goLeft = fx - a.work.minX < a.work.maxX - fx
        mailExitX = goLeft ? a.work.minX - 34 * scale : a.work.maxX + 34 * scale
        (carryPanel.contentView as? NSImageView)?.image = envelope
        carrying = !incoming
        enter(.mail)
    }

    func stepMail(_ dt: CGFloat, _ now: Double) {
        fy = mailGround
        if now - mailT > 15 { finishMail(); enter(.idle); return }   // never get stuck
        switch mailStage {
        case 0:   // off the edge
            dir = mailExitX > fx ? 1 : -1
            setAnimIf("run")
            fx += dir * min(abs(mailExitX - fx), runSpeed * dt)
            if abs(mailExitX - fx) < 1 {
                mailStage = 1; mailT = now
                panel.alphaValue = 0
                carrying = false
                carryPanel.orderOut(nil)
            }
        case 1:   // out of sight, at the post office
            if now - mailT > (mailIncoming ? 0.9 : 1.5) {
                mailStage = 2; mailT = now
                panel.alphaValue = 1
                carrying = mailIncoming
            }
        case 2:   // back home
            let tx = min(max(mailHomeX, mailL), mailR)
            dir = tx > fx ? 1 : -1
            setAnimIf(mailIncoming ? "run" : "walk")
            fx += dir * min(abs(tx - fx), (mailIncoming ? runSpeed : walkSpeed * 2) * dt)
            if abs(tx - fx) < 1 {
                mailStage = 3
                startJump(0, height: 22 * scale, after: .mail)    // ta-da!
            }
        default:
            let incoming = mailIncoming
            finishMail()
            playOverride = incoming ? 2.5 : 1.2
            enter(.play)
        }
    }

    func finishMail() {
        guard mailActive else { return }
        mailActive = false
        panel.alphaValue = 1
        carrying = false
        carryPanel.orderOut(nil)
        if mailIncoming && !mailQueue.isEmpty {
            let (from, text) = mailQueue.last!
            let more = mailQueue.count - 1
            mailQueue.removeAll()
            let body = text.count > 120 ? String(text.prefix(117)) + "…" : text
            showBubble(title: "💌 " + from + (more > 0 ? "  (+\(more) more)" : ""), body: body, seconds: 12)
        }
    }

    func showBubble(title: String, body: String, seconds: Double) {
        if bubble == nil {
            let b = BubblePanel()
            b.view.onClick = { [weak self] in
                self?.bubbleUntil = 0
                self?.bubble?.orderOut(nil)
                self?.openChat()
            }
            bubble = b
        }
        bubbleSize = bubble!.set(title: title, body: body, hint: "click to open chat")
        bubbleUntil = now + seconds
        updateBubble()
    }

    func updateBubble() {
        guard let b = bubble else { return }
        if now > bubbleUntil || panel.alphaValue == 0 {
            if b.isVisible { b.orderOut(nil) }
            return
        }
        let work = Pet.flipped(screen(at: bodyPoint).visibleFrame)
        let w = bubbleSize.width, h = bubbleSize.height
        let headTop = fy - 44 * scale
        let x = min(max(fx - w / 2, work.minX + 4), work.maxX - w - 4)
        let top = max(work.minY + 4, headTop - h - 2)
        let frame = NSRect(x: x.rounded(), y: (Pet.primaryHeight - top - h).rounded(), width: w, height: h)
        b.view.tailX = fx - x
        if b.frame != frame { b.setFrame(frame, display: true) }
        if !b.isVisible { b.orderFrontRegardless() }
    }

    // MARK: rendering

    func render(force: Bool) {
        let d = def(animName)
        var f = currentFrame()
        if f >= d.count { f = d.count - 1 }
        let sz = CGFloat(CELL) * scale
        let baked = d.row == JUMP_ROW ? JUMP_BAKED_DY[f] : 0
        let left = (fx - sz / 2).rounded()
        let top = (fy - (FEET_ROW + baked) * scale).rounded()
        let origin = CGPoint(x: left, y: Pet.primaryHeight - top - sz)
        curRow = d.row; curFrame = f

        if panel.frame.width != sz {
            panel.setFrame(NSRect(origin: origin, size: NSSize(width: sz, height: sz)), display: false)
            view.frame = NSRect(x: 0, y: 0, width: sz, height: sz)
            lastKey = ""
        } else if force || origin != lastOrigin {
            panel.setFrameOrigin(origin)
        }
        lastOrigin = origin
        updateCarry()
        updateBubble()

        let key = "\(d.row)-\(f)-\(dir < 0)"
        if force || key != lastKey {
            lastKey = key
            view.image = sheet.frames[d.row][f]
            view.mirrored = dir < 0
            view.needsDisplay = true
        }
    }

    /// Only the penguin's own (solid) pixels catch the mouse; clicks anywhere else,
    /// including on its soft shadow, go to the app underneath.
    func updateClickThrough() {
        if pressing || dragging { panel.ignoresMouseEvents = false; return }
        let fr = Pet.flipped(panel.frame)
        var hit = false
        if fr.contains(cursor) {
            var px = Int((cursor.x - fr.minX) / scale)
            let py = Int((cursor.y - fr.minY) / scale)
            if dir < 0 { px = CELL - 1 - px }
            hit = sheet.alpha(row: curRow, frame: curFrame, x: px, y: py) >= 200
        }
        if panel.ignoresMouseEvents == hit { panel.ignoresMouseEvents = !hit }
    }

    // MARK: menu

    func buildMenu() {
        statusItem = NSStatusBar.system.statusItem(withLength: NSStatusItem.squareLength)
        if let face = sheet.image.cropping(to: CGRect(x: 10, y: 12, width: 36, height: 36)) {
            statusItem.button?.image = NSImage(cgImage: face, size: NSSize(width: 18, height: 18))
        }
        statusItem.button?.toolTip = "Luci"

        let title = NSMenuItem(title: "Luci", action: nil, keyEquivalent: "")
        title.isEnabled = false
        menu.addItem(title)
        menu.addItem(.separator())
        let findItem = add("Find a File…", #selector(openFinder), key: "f")
        findItem.keyEquivalentModifierMask = [.control, .option]   // shows the global ⌃⌥F shortcut
        chatItem = add("Chat…", #selector(openChat), key: "m")
        chatItem.keyEquivalentModifierMask = [.control, .option]
        add("Come here", #selector(comeHere))
        add("Play", #selector(menuPlay))
        add("Go to sleep", #selector(menuSleep))
        add("Wake up", #selector(menuWake))
        chaseItem = add("Chase my mouse", #selector(toggleChase))
        chaseItem.state = chaseEnabled ? .on : .off

        let sizeMenu = NSMenu()
        for (name, s) in [("Small", 1.0), ("Medium", 2.0), ("Large", 3.0), ("Huge", 4.0)] {
            let it = NSMenuItem(title: name, action: #selector(setSize(_:)), keyEquivalent: "")
            it.target = self
            it.representedObject = s
            it.state = CGFloat(s) == scale ? .on : .off
            sizeItems.append(it)
            sizeMenu.addItem(it)
        }
        let sizeItem = NSMenuItem(title: "Size", action: nil, keyEquivalent: "")
        sizeItem.submenu = sizeMenu
        menu.addItem(sizeItem)

        loginItem = add("Open at Login", #selector(toggleLogin))
        loginItem.state = FileManager.default.fileExists(atPath: Pet.launchAgentURL.path) ? .on : .off
        menu.addItem(.separator())
        add("Quit Luci", #selector(quit), key: "q")
        statusItem.menu = menu
    }

    @discardableResult
    func add(_ title: String, _ sel: Selector, key: String = "") -> NSMenuItem {
        let it = NSMenuItem(title: title, action: sel, keyEquivalent: key)
        it.target = self
        menu.addItem(it)
        return it
    }

    func showMenu(_ event: NSEvent, in view: NSView) { NSMenu.popUpContextMenu(menu, with: event, for: view) }

    var busy: Bool { mode == .air || mode == .drag }

    /// drop the penguin in from the top of whichever screen the mouse is on
    @objc func comeHere() {
        let p = mouseLocation()
        let work = Pet.flipped(screen(at: p).visibleFrame)
        fx = min(max(p.x, work.minX + 20 * scale), work.maxX - 20 * scale)
        fy = work.minY + 44 * scale
        startAir(0, 0, after: .idle)
    }
    @objc func menuPlay() { if !busy { enter(.play) } }
    @objc func menuSleep() { if !busy { enterSleep(alreadySitting: mode == .sit, away: false) } }
    @objc func menuWake() { if mode == .sleep { startJump(0, height: 20 * scale, after: .stretch) } }
    @objc func toggleChase() {
        chaseEnabled.toggle()
        chaseItem.state = chaseEnabled ? .on : .off
        UserDefaults.standard.set(chaseEnabled, forKey: "chase")
    }
    @objc func setSize(_ sender: NSMenuItem) {
        guard let s = sender.representedObject as? Double else { return }
        scale = CGFloat(s)
        for it in sizeItems { it.state = (it.representedObject as? Double) == s ? .on : .off }
        UserDefaults.standard.set(s, forKey: "scale")
        render(force: true)
    }

    static var launchAgentURL: URL {
        FileManager.default.homeDirectoryForCurrentUser
            .appendingPathComponent("Library/LaunchAgents/com.luci.desktoppet.plist")
    }

    @objc func toggleLogin() {
        let url = Pet.launchAgentURL
        if FileManager.default.fileExists(atPath: url.path) {
            try? FileManager.default.removeItem(at: url)
            loginItem.state = .off
            return
        }
        if Pet.writeLaunchAgent() { loginItem.state = .on } else { NSSound.beep() }
    }

    @discardableResult
    static func writeLaunchAgent() -> Bool {
        let url = launchAgentURL
        let bundle = Bundle.main.bundlePath
        let args = bundle.hasSuffix(".app") ? ["/usr/bin/open", "-a", bundle] : [Bundle.main.executablePath ?? bundle]
        let plist: [String: Any] = ["Label": "com.luci.desktoppet", "ProgramArguments": args, "RunAtLoad": true]
        do {
            try FileManager.default.createDirectory(at: url.deletingLastPathComponent(), withIntermediateDirectories: true)
            let data = try PropertyListSerialization.data(fromPropertyList: plist, format: .xml, options: 0)
            try data.write(to: url)
            return true
        } catch {
            return false
        }
    }

    /// One-time carry-over from builds that were called "Penguin Pet": keep the user's
    /// size / chase settings and their Open-at-Login choice.
    static func migrateFromPenguinPet() {
        let defaults = UserDefaults.standard
        if defaults.object(forKey: "scale") == nil, let old = UserDefaults(suiteName: "com.penguinpet.desktoppet") {
            if let s = old.object(forKey: "scale") { defaults.set(s, forKey: "scale") }
            if let c = old.object(forKey: "chase") { defaults.set(c, forKey: "chase") }
        }
        let oldAgent = FileManager.default.homeDirectoryForCurrentUser
            .appendingPathComponent("Library/LaunchAgents/com.penguinpet.desktoppet.plist")
        if FileManager.default.fileExists(atPath: oldAgent.path) {
            try? FileManager.default.removeItem(at: oldAgent)
            writeLaunchAgent()
        }
    }

    @objc func quit() { NSApp.terminate(nil) }
}

// MARK: - Launch

/// Even with no menu bar of its own, Luci needs an Edit menu so ⌘C / ⌘V / ⌘A work in its text
/// fields (pasting a pairing code!). It shows while the chat window is open.
func buildMainMenu() {
    let main = NSMenu()
    func sub(_ title: String, _ items: [(String, Selector, String)]) {
        let holder = NSMenuItem()
        let m = NSMenu(title: title)
        for (t, s, k) in items { m.addItem(withTitle: t, action: s, keyEquivalent: k) }
        holder.submenu = m
        main.addItem(holder)
    }
    sub("Luci", [("Quit Luci", #selector(NSApplication.terminate(_:)), "q")])
    sub("Edit", [("Undo", Selector(("undo:")), "z"), ("Redo", Selector(("redo:")), "Z"),
                 ("Cut", #selector(NSText.cut(_:)), "x"), ("Copy", #selector(NSText.copy(_:)), "c"),
                 ("Paste", #selector(NSText.paste(_:)), "v"), ("Select All", #selector(NSText.selectAll(_:)), "a")])
    sub("Window", [("Close", #selector(NSWindow.performClose(_:)), "w"), ("Minimize", #selector(NSWindow.performMiniaturize(_:)), "m")])
    NSApp.mainMenu = main
}

func findSheet() -> URL? {
    if let u = Bundle.main.url(forResource: "penguin_spritesheet", withExtension: "png") { return u }
    let exeDir = URL(fileURLWithPath: CommandLine.arguments[0]).deletingLastPathComponent()
    for rel in ["penguin_spritesheet.png", "../windows-pet/penguin_spritesheet.png", "../sprites/penguin_spritesheet.png"] {
        let u = exeDir.appendingPathComponent(rel)
        if FileManager.default.fileExists(atPath: u.path) { return u }
    }
    return nil
}

let app = NSApplication.shared
app.setActivationPolicy(.accessory)   // no Dock icon, no app menu

if let id = Bundle.main.bundleIdentifier,
   NSRunningApplication.runningApplications(withBundleIdentifier: id).count > 1 {
    exit(0)   // already running
}

guard let url = findSheet(), let sheet = Sheet(url: url) else {
    let alert = NSAlert()
    alert.messageText = "Luci couldn't find penguin_spritesheet.png"
    alert.runModal()
    exit(1)
}
Pet.migrateFromPenguinPet()
buildMainMenu()
let pet = Pet(sheet: sheet)
pet.chat = ChatCenter(pet: pet)
pet.chatUnreadChanged()

// Global shortcut ⌃⌥F opens the file finder from anywhere (no extra permissions needed).
var findHotKey: EventHotKeyRef?
var chatHotKey: EventHotKeyRef?
do {
    var spec = EventTypeSpec(eventClass: OSType(kEventClassKeyboard), eventKind: UInt32(kEventHotKeyPressed))
    InstallEventHandler(GetApplicationEventTarget(), { _, event, _ in
        var hk = EventHotKeyID()
        GetEventParameter(event, EventParamName(kEventParamDirectObject), EventParamType(typeEventHotKeyID),
                          nil, MemoryLayout<EventHotKeyID>.size, nil, &hk)
        let which = hk.id
        DispatchQueue.main.async { if which == 2 { pet.openChat() } else { pet.openFinder() } }
        return noErr
    }, 1, &spec, nil, nil)
    let hotKeyID = EventHotKeyID(signature: OSType(0x4C55_4349), id: 1)   // 'LUCI'
    let hotKeyStatus = RegisterEventHotKey(UInt32(kVK_ANSI_F), UInt32(controlKey | optionKey), hotKeyID,
                                           GetApplicationEventTarget(), 0, &findHotKey)
    // ⌃⌥M opens Luci Chat
    RegisterEventHotKey(UInt32(kVK_ANSI_M), UInt32(controlKey | optionKey), EventHotKeyID(signature: OSType(0x4C55_4349), id: 2),
                        GetApplicationEventTarget(), 0, &chatHotKey)
    if ProcessInfo.processInfo.environment["LUCI_DEBUG"] == "1" {
        FileHandle.standardError.write("HOTKEY status=\(hotKeyStatus)\n".data(using: .utf8)!)
    }
}

// Test hook, only when launched with LUCI_DEBUG=1: drive the finder from the terminal with
//   distributed notifications named "com.luci.debug" (object: "open", "type:<text>", "state").
if ProcessInfo.processInfo.environment["LUCI_DEBUG"] == "1" {
    DistributedNotificationCenter.default().addObserver(forName: Notification.Name("com.luci.debug"), object: nil, queue: .main) { note in
        let cmd = note.object as? String ?? ""
        if cmd == "open" { pet.openFinder() }
        else if cmd == "chat" { pet.openChat() }
        else if cmd.hasPrefix("chatsend:") { pet.chat.sendText(String(cmd.dropFirst(9))) }
        else if cmd == "chatpoke" { pet.chat.sendPoke() }
        else if cmd == "chatclose" { pet.chat.window?.window.performClose(nil) }
        else if cmd.hasPrefix("chatcreate:") { _ = pet.chat.createCode(name: String(cmd.dropFirst(11))); pet.chat.window?.refreshAll() }
        else if cmd.hasPrefix("chatjoin:") {
            let parts = cmd.dropFirst(9).split(separator: ":", maxSplits: 1).map(String.init)
            _ = pet.chat.join(code: parts[0], name: parts.count > 1 ? parts[1] : "Tester"); pet.chat.window?.refreshAll()
        }
        else if cmd == "chatunpair" { pet.chat.unpair() }
        else if cmd.hasPrefix("chatsnap:"), let v = pet.chat.window?.window.contentView,
                let rep = v.bitmapImageRepForCachingDisplay(in: v.bounds) {
            v.cacheDisplay(in: v.bounds, to: rep)
            try? rep.representation(using: .png, properties: [:])?.write(to: URL(fileURLWithPath: String(cmd.dropFirst(9))))
        }
        else if cmd == "chatstate" {
            let c = pet.chat!
            FileHandle.standardError.write(("CHAT code=\(c.code ?? "-") topic=\(c.link?.keys.topic ?? "-") connected=\(c.connected) " +
                "partner=\(c.partnerKnown ? c.partnerName : "-") presence=\(c.presence().0) unread=\(c.unread) " +
                "entries=\(c.entries.map { "\($0.mine ? ">" : "<")\($0.kind):\($0.text)\($0.failed == true ? "!" : "")\($0.sending == true ? "~" : "")" }) " +
                "mode=\(pet.mode) mail=\(pet.mailActive) stage=\(pet.mailStage) fx=\(Int(pet.fx)) alpha=\(pet.panel.alphaValue) " +
                "bubble=\(pet.bubble?.isVisible ?? false) carry=\(pet.carrying)\n").data(using: .utf8)!)
        }
        else if cmd.hasPrefix("fetch:") { pet.fetch(URL(fileURLWithPath: String(cmd.dropFirst(6)))) }
        else if cmd.hasPrefix("type:"), let f = pet.finder {
            f.field.stringValue = String(cmd.dropFirst(5)); f.searchChanged()
        } else if cmd.hasPrefix("snap:"), let v = pet.finder?.panel.contentView,
                  let rep = v.bitmapImageRepForCachingDisplay(in: v.bounds) {
            v.cacheDisplay(in: v.bounds, to: rep)
            try? rep.representation(using: .png, properties: [:])?.write(to: URL(fileURLWithPath: String(cmd.dropFirst(5))))
        } else if cmd == "views", let v = pet.finder?.panel.contentView {
            for s in v.subviews {
                FileHandle.standardError.write("VIEW \(s.className) frame=\(s.frame) hidden=\(s.isHidden)\n".data(using: .utf8)!)
            }
        } else if cmd == "state" {
            let f = pet.finder
            FileHandle.standardError.write(("STATE appActive=\(NSApp.isActive) finder=\(f != nil) visible=\(f?.panel.isVisible ?? false) " +
                "key=\(f?.panel.isKeyWindow ?? false) keyWindow=\(String(describing: NSApp.keyWindow?.title)) " +
                "firstResponder=\(String(describing: f?.panel.firstResponder?.className)) results=\(f?.results.count ?? -1) " +
                "status=\(f?.status.stringValue ?? "-") frame=\(f?.panel.frame ?? .zero)\n").data(using: .utf8)!)
        }
    }
}
app.run()
