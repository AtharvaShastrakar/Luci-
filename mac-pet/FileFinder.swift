// "Find a file" window for Luci (macOS).
//
// Searches file and folder names with Spotlight (the same index as ⌘-Space) across your
// home folder and Applications, newest first.
//
// Keys: type to search · Return opens · ⌘-Return shows in Finder · ↓ moves into the list ·
// Esc closes.

import AppKit

final class FinderPanel: NSPanel {
    override var canBecomeKey: Bool { true }
    var onEscape: (() -> Void)?
    override func cancelOperation(_ sender: Any?) { onEscape?() }
}

final class FinderController: NSObject, NSWindowDelegate, NSTableViewDataSource, NSTableViewDelegate, NSSearchFieldDelegate {
    static let maxResults = 40

    weak var pet: Pet?
    let panel: FinderPanel
    let field = NSSearchField()
    let table = NSTableView()
    let status = NSTextField(labelWithString: "Type part of a file or folder name.")
    var results: [URL] = []
    var query: NSMetadataQuery?

    init(pet: Pet) {
        self.pet = pet
        panel = FinderPanel(contentRect: NSRect(x: 0, y: 0, width: 480, height: 340),
                            styleMask: [.titled, .closable, .utilityWindow, .nonactivatingPanel],
                            backing: .buffered, defer: false)
        super.init()
        panel.title = "Find a file"
        panel.level = .floating
        panel.isReleasedWhenClosed = false
        panel.hidesOnDeactivate = false
        panel.collectionBehavior = [.canJoinAllSpaces, .fullScreenNone]
        panel.delegate = self
        panel.onEscape = { [weak self] in self?.panel.close() }

        let content = panel.contentView!
        field.frame = NSRect(x: 12, y: 300, width: 456, height: 28)
        field.autoresizingMask = [.width, .minYMargin]
        field.placeholderString = "Search files and folders"
        field.font = .systemFont(ofSize: 15)
        field.sendsSearchStringImmediately = false
        field.target = self
        field.action = #selector(searchChanged)
        field.delegate = self
        content.addSubview(field)

        for (id, title, width) in [("name", "Name", 190.0), ("folder", "Folder", 260.0)] {
            let col = NSTableColumn(identifier: NSUserInterfaceItemIdentifier(id))
            col.title = title
            col.width = width
            table.addTableColumn(col)
        }
        table.dataSource = self
        table.delegate = self
        table.rowHeight = 22
        table.usesAlternatingRowBackgroundColors = true
        table.target = self
        table.doubleAction = #selector(openClicked)
        let scroll = NSScrollView(frame: NSRect(x: 12, y: 52, width: 456, height: 238))
        scroll.autoresizingMask = [.width, .height]
        scroll.documentView = table
        scroll.hasVerticalScroller = true
        scroll.borderType = .bezelBorder
        content.addSubview(scroll)

        status.frame = NSRect(x: 12, y: 18, width: 220, height: 18)
        status.textColor = .secondaryLabelColor
        status.lineBreakMode = .byTruncatingTail
        content.addSubview(status)

        let reveal = NSButton(title: "Show in Finder", target: self, action: #selector(revealClicked))
        reveal.frame = NSRect(x: 236, y: 10, width: 136, height: 32)
        reveal.autoresizingMask = [.minXMargin]
        content.addSubview(reveal)
        let open = NSButton(title: "Fetch it!", target: self, action: #selector(openClicked))
        open.frame = NSRect(x: 376, y: 10, width: 92, height: 32)
        open.autoresizingMask = [.minXMargin]
        open.keyEquivalent = "\r"
        content.addSubview(open)
    }

    /// Show the window just above the penguin's head (top-left-origin coordinates).
    func show(abovePetHead head: CGPoint, on screen: NSScreen) {
        let vis = screen.visibleFrame
        let size = panel.frame.size
        let cocoaHeadY = Pet.primaryHeight - head.y
        var x = head.x - size.width / 2
        var y = cocoaHeadY + 10
        x = max(vis.minX, min(vis.maxX - size.width, x))
        y = max(vis.minY, min(vis.maxY - size.height, y))
        panel.setFrameOrigin(NSPoint(x: x, y: y))
        bringToFront()
    }

    // A non-activating panel can take the keyboard even when macOS refuses to make an
    // accessory app active, so typing always lands in the search field.
    func bringToFront() {
        if #available(macOS 14.0, *) { NSApp.activate() } else { NSApp.activate(ignoringOtherApps: true) }
        panel.orderFrontRegardless()
        panel.makeKey()
        panel.makeFirstResponder(field)
    }

    func windowWillClose(_ notification: Notification) {
        stopQuery()
        pet?.finderClosed()
    }

    // MARK: search

    @objc func searchChanged() {
        stopQuery()
        let term = field.stringValue.trimmingCharacters(in: .whitespaces)
        results = []
        table.reloadData()
        guard !term.isEmpty else {
            status.stringValue = "Type part of a file or folder name."
            pet?.finderIdle()
            return
        }
        status.stringValue = "Searching…"
        pet?.searchStarted()

        let preds: [NSPredicate] = term.split(separator: " ").map { word in
            let safe = String(word).replacingOccurrences(of: "\\", with: "\\\\")
                .replacingOccurrences(of: "*", with: "\\*").replacingOccurrences(of: "?", with: "\\?")
            return NSPredicate(format: "%K LIKE[cd] %@", NSMetadataItemFSNameKey, "*\(safe)*")
        }
        let q = NSMetadataQuery()
        // Spotlight rejects an AND group with a single condition, so only wrap two or more words
        q.predicate = preds.count == 1 ? preds[0] : NSCompoundPredicate(andPredicateWithSubpredicates: preds)
        q.searchScopes = [NSMetadataQueryUserHomeScope, "/Applications", "/System/Applications"]
        q.sortDescriptors = [NSSortDescriptor(key: NSMetadataItemFSContentChangeDateKey, ascending: false)]
        NotificationCenter.default.addObserver(self, selector: #selector(gathered(_:)),
                                               name: .NSMetadataQueryDidFinishGathering, object: q)
        query = q
        if !q.start() {
            status.stringValue = "Spotlight isn't available."
            pet?.searchFinished(count: 0)
        }
    }

    @objc func gathered(_ note: Notification) {
        guard let q = note.object as? NSMetadataQuery, q === query else { return }
        q.disableUpdates()
        // skip app-internal clutter in ~/Library; keep your own files and apps
        let hiddenLib = FileManager.default.homeDirectoryForCurrentUser.path + "/Library/"
        var urls: [URL] = []
        var total = 0
        for i in 0..<min(q.resultCount, 2000) {
            guard let item = q.result(at: i) as? NSMetadataItem,
                  let path = item.value(forAttribute: NSMetadataItemPathKey) as? String,
                  !path.hasPrefix(hiddenLib) else { continue }
            total += 1
            if urls.count < FinderController.maxResults { urls.append(URL(fileURLWithPath: path)) }
        }
        stopQuery()
        results = urls
        table.reloadData()
        if !urls.isEmpty { table.selectRowIndexes(IndexSet(integer: 0), byExtendingSelection: false) }
        status.stringValue = total == 0 ? "No matches. Luci looked everywhere!"
            : "\(total) found" + (total > urls.count ? " · showing newest \(urls.count)" : "")
        pet?.searchFinished(count: urls.count)
    }

    func stopQuery() {
        if let q = query {
            q.stop()
            NotificationCenter.default.removeObserver(self, name: .NSMetadataQueryDidFinishGathering, object: q)
        }
        query = nil
    }

    // MARK: open / reveal

    var selectedURL: URL? {
        let row = table.selectedRow >= 0 ? table.selectedRow : 0
        return row < results.count ? results[row] : nil
    }

    /// Luci runs to Finder, grabs the file and opens it for you
    @objc func openClicked() {
        guard let url = selectedURL else { return }
        pet?.fetch(url)
        panel.close()
    }

    @objc func revealClicked() {
        guard let url = selectedURL else { return }
        NSWorkspace.shared.activateFileViewerSelecting([url])
        pet?.fileOpened()
    }

    // Return / ⌘-Return / ↓ / Esc while typing in the search field
    func control(_ control: NSControl, textView: NSTextView, doCommandBy sel: Selector) -> Bool {
        switch sel {
        case #selector(NSResponder.insertNewline(_:)):
            if NSEvent.modifierFlags.contains(.command) { revealClicked() } else { openClicked() }
            return true
        case #selector(NSResponder.moveDown(_:)):
            if !results.isEmpty {
                panel.makeFirstResponder(table)
                table.selectRowIndexes(IndexSet(integer: 0), byExtendingSelection: false)
            }
            return true
        case #selector(NSResponder.cancelOperation(_:)):
            panel.close()
            return true
        default:
            return false
        }
    }

    // MARK: table

    func numberOfRows(in tableView: NSTableView) -> Int { results.count }

    func tableView(_ tableView: NSTableView, viewFor tableColumn: NSTableColumn?, row: Int) -> NSView? {
        let url = results[row]
        let isName = tableColumn?.identifier.rawValue == "name"
        let id = NSUserInterfaceItemIdentifier(isName ? "nameCell" : "folderCell")
        let cell = (tableView.makeView(withIdentifier: id, owner: self) as? NSTableCellView) ?? {
            let c = NSTableCellView()
            c.identifier = id
            let label = NSTextField(labelWithString: "")
            label.lineBreakMode = isName ? .byTruncatingTail : .byTruncatingHead
            label.translatesAutoresizingMaskIntoConstraints = false
            c.addSubview(label)
            c.textField = label
            if isName {
                let icon = NSImageView()
                icon.translatesAutoresizingMaskIntoConstraints = false
                c.addSubview(icon)
                c.imageView = icon
                NSLayoutConstraint.activate([
                    icon.leadingAnchor.constraint(equalTo: c.leadingAnchor, constant: 2),
                    icon.centerYAnchor.constraint(equalTo: c.centerYAnchor),
                    icon.widthAnchor.constraint(equalToConstant: 16),
                    icon.heightAnchor.constraint(equalToConstant: 16),
                    label.leadingAnchor.constraint(equalTo: icon.trailingAnchor, constant: 5),
                ])
            } else {
                label.leadingAnchor.constraint(equalTo: c.leadingAnchor, constant: 2).isActive = true
                label.textColor = .secondaryLabelColor
            }
            NSLayoutConstraint.activate([
                label.trailingAnchor.constraint(equalTo: c.trailingAnchor, constant: -2),
                label.centerYAnchor.constraint(equalTo: c.centerYAnchor),
            ])
            return c
        }()
        if isName {
            cell.textField?.stringValue = FileManager.default.displayName(atPath: url.path)
            cell.imageView?.image = NSWorkspace.shared.icon(forFile: url.path)
        } else {
            cell.textField?.stringValue = (url.deletingLastPathComponent().path as NSString).abbreviatingWithTildeInPath
        }
        cell.toolTip = url.path
        return cell
    }
}
