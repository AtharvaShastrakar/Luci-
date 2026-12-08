// Luci Chat (Windows): conversation state, the chat window, the speech bubble above Luci's
// head, and Luci's mail runs. The wire protocol lives in ChatProtocol.cs and matches the Mac.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Serialization;
using System.Windows.Forms;
using Microsoft.Win32;

namespace Luci
{
    [DataContract]
    class ChatEntry
    {
        [DataMember(Name = "id")] public string Id;
        [DataMember(Name = "mine")] public bool Mine;
        [DataMember(Name = "kind")] public string Kind;     // msg | poke | info
        [DataMember(Name = "text")] public string Text;
        [DataMember(Name = "ts")] public double Ts;
        [DataMember(Name = "sending", EmitDefaultValue = false)] public bool Sending;
        [DataMember(Name = "failed", EmitDefaultValue = false)] public bool Failed;
    }

    // ====================================================================== conversation state
    class ChatCenter
    {
        readonly PetForm pet;
        ChatLink link;
        public readonly List<ChatEntry> Entries = new List<ChatEntry>();
        public ChatForm Window;
        public bool Connected;
        int unread;
        double helloAt, lastBeat;
        string myState = "online";
        readonly Timer timer = new Timer();
        public readonly string DeviceId;

        const string Key = @"Software\Luci";

        static string Get(string name)
        {
            try { using (RegistryKey k = Registry.CurrentUser.OpenSubKey(Key)) return k == null ? null : k.GetValue(name) as string; }
            catch { return null; }
        }

        static void Put(string name, string value)
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.CreateSubKey(Key))
                {
                    if (value == null) k.DeleteValue(name, false); else k.SetValue(name, value);
                }
            }
            catch { }
        }

        public string Code { get { return Get("ChatCode"); } }
        public bool IsCreator { get { return Get("ChatCreator") == "1"; } }
        public string MyName { get { return Get("ChatName") ?? ""; } set { Put("ChatName", value); } }
        public bool PartnerKnown { get { return Get("ChatPartner") != null; } }
        public string PartnerName { get { return Get("ChatPartner") ?? "your person"; } }
        string PartnerState { get { return Get("ChatPartnerState") ?? "offline"; } set { Put("ChatPartnerState", value); } }
        double PartnerSeen
        {
            get { double d; return double.TryParse(Get("ChatPartnerSeen"), NumberStyles.Float, CultureInfo.InvariantCulture, out d) ? d : 0; }
            set { Put("ChatPartnerSeen", value.ToString("R", CultureInfo.InvariantCulture)); }
        }
        public static double Now { get { return (DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds; } }
        public int Unread { get { return unread; } set { if (unread != value) { unread = value; pet.OnChatUnreadChanged(); } } }
        public bool CanSend { get { return link != null; } }

        static string HistoryPath
        {
            get
            {
                string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Luci");
                try { Directory.CreateDirectory(dir); } catch { }
                return Path.Combine(dir, "chat.json");
            }
        }

        public ChatCenter(PetForm pet)
        {
            this.pet = pet;
            DeviceId = Get("ChatDevice");
            if (DeviceId == null) { DeviceId = LuciCrypto.RandomHex(8); Put("ChatDevice", DeviceId); }
            Load();
            if (Code != null) StartLink();
            timer.Interval = 20000;
            timer.Tick += delegate { Tick(); };
            timer.Start();
            SystemEvents.PowerModeChanged += OnPower;
        }

        void OnPower(object sender, PowerModeChangedEventArgs e)
        {
            if (e.Mode == PowerModes.Resume && link != null) link.ReconnectNow();
        }

        void Post(Action a)
        {
            try { if (!pet.IsDisposed && pet.IsHandleCreated) pet.BeginInvoke(a); }
            catch (InvalidOperationException) { }
        }

        // ---------------------------------------------------------------- pairing
        public string CreateCode(string name)
        {
            string c = LuciCrypto.NewCode();
            SetPaired(c, name, true);
            return c;
        }

        public bool Join(string raw, string name)
        {
            string n = LuciCrypto.Normalize(raw);
            if (n.Length != 16) return false;
            SetPaired(LuciCrypto.Pretty(n), name, false);
            return true;
        }

        void SetPaired(string code, string name, bool creator)
        {
            if (link != null) { link.Stop(); link = null; }
            MyName = name;
            Put("ChatCode", code);
            Put("ChatCreator", creator ? "1" : "0");
            foreach (string k in new[] { "ChatLastId", "ChatPartner", "ChatPartnerState", "ChatPartnerSeen" }) Put(k, null);
            Entries.Clear();
            Save();
            Unread = 0;
            StartLink();
            pet.OnChatUnreadChanged();
        }

        public void Unpair()
        {
            if (link != null) { link.Send(MakePacket("bye", null), null); link.Stop(); }
            link = null;
            Connected = false;
            foreach (string k in new[] { "ChatCode", "ChatCreator", "ChatLastId", "ChatPartner", "ChatPartnerState", "ChatPartnerSeen" }) Put(k, null);
            Entries.Clear();
            Save();
            Unread = 0;
            pet.OnChatUnreadChanged();
            if (Window != null) Window.RefreshAll();
        }

        // ---------------------------------------------------------------- link
        void StartLink()
        {
            string c = Code;
            if (c == null) return;
            var l = new ChatLink(c, DeviceId, Get("ChatLastId"), Post);
            l.ConnectionChanged += OnConnection;
            l.PacketReceived += Received;
            l.LastIdChanged += delegate (string id) { Put("ChatLastId", id); };
            link = l;
            helloAt = 0;
            l.Start();
        }

        void OnConnection(bool up)
        {
            Connected = up;
            // "hello" asks the other Luci to answer with its state, so both know who's around
            if (up && Now - helloAt > 600) { helloAt = Now; SendControl("hello"); }
            if (Window != null) Window.RefreshHeader();
        }

        Packet MakePacket(string kind, string text)
        {
            return new Packet { V = 1, K = kind, Id = LuciCrypto.RandomHex(8), From = DeviceId, Name = MyName, Text = text, Ts = Now, St = myState };
        }

        void SendControl(string kind)
        {
            lastBeat = Now;
            if (link != null) link.Send(MakePacket(kind, null), null);
        }

        [StructLayout(LayoutKind.Sequential)] struct LASTINPUTINFO { public uint cbSize; public uint dwTime; }
        [DllImport("user32.dll")] static extern bool GetLastInputInfo(ref LASTINPUTINFO plii);

        static double IdleSeconds()
        {
            var li = new LASTINPUTINFO();
            li.cbSize = (uint)Marshal.SizeOf(typeof(LASTINPUTINFO));
            if (!GetLastInputInfo(ref li)) return 0;
            return unchecked((uint)Environment.TickCount - li.dwTime) / 1000.0;
        }

        void Tick()
        {
            if (link == null) return;
            string st = IdleSeconds() > 300 ? "away" : "online";
            if (st != myState) { myState = st; SendControl("state"); }
            else if (Connected && Now - lastBeat > 1800) SendControl("state");   // heartbeat
            if (Window != null) Window.RefreshHeader();
        }

        public void Goodbye()
        {
            if (link == null || !Connected) return;
            myState = "offline";
            link.SendBlocking(MakePacket("bye", null), 1500);
            link.Stop();
        }

        void Received(Packet p)
        {
            bool wasKnown = PartnerKnown;
            string name = (p.Name ?? "").Trim();
            if (name.Length > 0) Put("ChatPartner", name.Length > 40 ? name.Substring(0, 40) : name);
            else if (!wasKnown) Put("ChatPartner", "your person");
            PartnerSeen = Now;
            PartnerState = p.K == "bye" ? "offline" : (p.St ?? "online");

            if (!wasKnown)
            {
                Add(new ChatEntry { Id = LuciCrypto.RandomHex(8), Kind = "info", Text = "You and " + PartnerName + " are linked ♥", Ts = Now });
                pet.OnChatPartnerJoined(PartnerName);
                if (Window != null) Window.RefreshAll();
            }
            switch (p.K)
            {
                case "hello":
                    SendControl("state");
                    break;
                case "msg":
                    if (string.IsNullOrEmpty(p.Text) || Has(p.Id)) break;
                    Add(new ChatEntry { Id = p.Id, Kind = "msg", Text = p.Text, Ts = p.Ts });
                    bool looking = Window != null && Window.IsLooking;
                    if (!looking) Unread++;
                    pet.OnChatMessage(PartnerName, p.Text, looking);
                    break;
                case "poke":
                    if (Has(p.Id)) break;
                    Add(new ChatEntry { Id = p.Id, Kind = "poke", Text = PartnerName + " poked you", Ts = p.Ts });
                    pet.OnChatPoked(PartnerName);
                    break;
            }
            if (Window != null) Window.RefreshHeader();
        }

        bool Has(string id) { foreach (ChatEntry e in Entries) if (e.Id == id) return true; return false; }

        // ---------------------------------------------------------------- sending
        public void SendText(string raw)
        {
            string text = (raw ?? "").Trim();
            if (text.Length > 1000) text = text.Substring(0, 1000);
            if (text.Length == 0 || !CanSend) return;
            Packet p = MakePacket("msg", text);
            Add(new ChatEntry { Id = p.Id, Mine = true, Kind = "msg", Text = text, Ts = p.Ts, Sending = true });
            Deliver(p, 1);
            pet.OnChatSent();
        }

        public void SendPoke()
        {
            if (!CanSend) return;
            Packet p = MakePacket("poke", null);
            Add(new ChatEntry { Id = p.Id, Mine = true, Kind = "poke", Text = "You poked " + PartnerName, Ts = p.Ts });
            Deliver(p, 1);
            pet.OnChatPokeSent();
        }

        public void Retry(string id)
        {
            foreach (ChatEntry e in Entries)
            {
                if (e.Id != id || !e.Mine) continue;
                e.Failed = false; e.Sending = true;
                Changed();
                bool poke = e.Kind == "poke";
                Deliver(new Packet { V = 1, K = poke ? "poke" : "msg", Id = e.Id, From = DeviceId, Name = MyName,
                                     Text = poke ? null : e.Text, Ts = e.Ts, St = myState }, 1);
                return;
            }
        }

        void Deliver(Packet p, int attempt)
        {
            if (link == null) { Mark(p.Id, true); return; }
            link.Send(p, delegate (bool ok)
            {
                if (ok) Mark(p.Id, false);
                else if (attempt < 3)
                {
                    var wait = new Timer { Interval = attempt * 3000 };
                    wait.Tick += delegate { wait.Stop(); wait.Dispose(); Deliver(p, attempt + 1); };
                    wait.Start();
                }
                else Mark(p.Id, true);
            });
        }

        void Mark(string id, bool failed)
        {
            foreach (ChatEntry e in Entries)
                if (e.Id == id) { e.Sending = false; e.Failed = failed; Changed(); return; }
        }

        // ---------------------------------------------------------------- history
        void Add(ChatEntry e)
        {
            Entries.Add(e);
            if (Entries.Count > 1000) Entries.RemoveRange(0, Entries.Count - 1000);
            Changed();
        }

        void Changed()
        {
            Save();
            if (Window != null) Window.ReloadMessages();
        }

        void Load()
        {
            try
            {
                if (!File.Exists(HistoryPath)) return;
                var list = LuciCrypto.FromJson<List<ChatEntry>>(File.ReadAllBytes(HistoryPath));
                if (list == null) return;
                foreach (ChatEntry e in list) if (e.Sending) { e.Sending = false; e.Failed = true; }   // quit before it went out
                Entries.AddRange(list);
            }
            catch { }
        }

        void Save()
        {
            try
            {
                string tmp = HistoryPath + ".tmp";
                File.WriteAllBytes(tmp, LuciCrypto.ToJson(Entries));
                if (File.Exists(HistoryPath)) File.Delete(HistoryPath);
                File.Move(tmp, HistoryPath);
            }
            catch { }
        }

        // ---------------------------------------------------------------- window
        public void OpenWindow()
        {
            if (Window == null || Window.IsDisposed) Window = new ChatForm(this, pet.AppIcon, pet.Face(96));
            Window.ShowAndFocus();
            Unread = 0;
        }

        public string Presence(out Color color)
        {
            color = Color.Gray;
            if (Code == null) return "not linked yet";
            if (!PartnerKnown) return "waiting for them to join...";
            if (!Connected) return "connecting...";
            double seen = PartnerSeen, age = Now - seen;
            if (seen == 0) return "offline";
            if (PartnerState == "offline" || age > 70 * 60) return "last seen " + Ago(age);
            if (PartnerState == "away") { color = Color.DarkOrange; return "away"; }
            color = Color.FromArgb(40, 170, 70);
            return "online";
        }

        static string Ago(double s)
        {
            if (s < 90) return "just now";
            if (s < 3600) return (int)(s / 60) + " min ago";
            if (s < 86400) return (int)(s / 3600) + " h ago";
            return (int)(s / 86400) + " d ago";
        }
    }

    // ====================================================================== chat window
    class ChatForm : Form
    {
        readonly ChatCenter center;
        readonly float k;
        readonly Panel chatPanel = new Panel(), pairPanel = new Panel(), pairBox = new Panel();
        readonly Label nameLabel = new Label(), statusLabel = new Label();
        readonly MessagesPanel messages = new MessagesPanel();
        readonly TextBox input = new TextBox();
        readonly TextBox myNameBox = new TextBox(), codeBox = new TextBox(), joinBox = new TextBox();
        readonly Button createBtn = new Button(), copyBtn = new Button(), joinBtn = new Button();
        readonly Label waitLabel = new Label(), errorLabel = new Label();

        int S(double v) { return (int)Math.Round(v * k); }

        public bool IsLooking
        {
            get { return Visible && WindowState != FormWindowState.Minimized && Form.ActiveForm == this && chatPanel.Visible; }
        }

        public ChatForm(ChatCenter center, Icon icon, Bitmap face)
        {
            this.center = center;
            using (Graphics g = Graphics.FromHwnd(IntPtr.Zero)) k = g.DpiX / 96f;
            Text = "Luci Chat";
            if (icon != null) try { Icon = icon; } catch { }
            Font = new Font("Segoe UI", 9.5f);
            ClientSize = new Size(S(380), S(560));
            MinimumSize = new Size(S(320), S(460));
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Color.White;
            BuildChat(face);
            BuildPair(face);
            Controls.Add(chatPanel);
            Controls.Add(pairPanel);
            RefreshAll();
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            if (center.Window == this) center.Window = null;
            base.OnFormClosed(e);
        }

        protected override void OnActivated(EventArgs e)
        {
            base.OnActivated(e);
            if (chatPanel.Visible) center.Unread = 0;
        }

        Button MakeButton(string text, int w, EventHandler click)
        {
            var b = new Button { Text = text, Width = S(w), Height = S(30), FlatStyle = FlatStyle.System };
            b.Click += click;
            return b;
        }

        void BuildChat(Bitmap faceImage)
        {
            chatPanel.Dock = DockStyle.Fill;

            var header = new Panel { Dock = DockStyle.Top, Height = S(58), BackColor = Color.FromArgb(246, 249, 252) };
            var face = new PictureBox { Left = S(12), Top = S(10), Width = S(38), Height = S(38), SizeMode = PictureBoxSizeMode.Zoom };
            face.Image = faceImage;
            header.Controls.Add(face);
            nameLabel.SetBounds(S(58), S(9), S(240), S(22));
            nameLabel.Font = new Font("Segoe UI", 11.5f, FontStyle.Bold);
            nameLabel.AutoEllipsis = true;
            nameLabel.Anchor = AnchorStyles.Left | AnchorStyles.Top | AnchorStyles.Right;
            header.Controls.Add(nameLabel);
            statusLabel.SetBounds(S(59), S(32), S(240), S(18));
            statusLabel.Font = new Font("Segoe UI", 8.5f);
            statusLabel.Anchor = AnchorStyles.Left | AnchorStyles.Top | AnchorStyles.Right;
            header.Controls.Add(statusLabel);
            var more = new Button { Text = "⋯", Width = S(38), Height = S(30), FlatStyle = FlatStyle.System };
            more.Left = header.Width - more.Width - S(10);
            more.Top = S(14);
            more.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            var moreMenu = new ContextMenuStrip();
            moreMenu.Items.Add("Change my name...", null, delegate { ChangeName(); });
            moreMenu.Items.Add("Show pairing code", null, delegate { ShowCode(); });
            moreMenu.Items.Add("Unlink...", null, delegate { Unlink(); });
            more.Click += delegate { moreMenu.Show(more, new Point(0, more.Height)); };
            header.Controls.Add(more);
            header.Resize += delegate { more.Left = header.Width - more.Width - S(10); nameLabel.Width = statusLabel.Width = Math.Max(S(60), more.Left - S(64)); };

            var bottom = new Panel { Dock = DockStyle.Bottom, Height = S(50), BackColor = Color.FromArgb(246, 249, 252) };
            var poke = MakeButton("Poke", 52, delegate { center.SendPoke(); });
            poke.Left = S(8); poke.Top = S(10);
            new ToolTip().SetToolTip(poke, "Their Luci jumps");
            bottom.Controls.Add(poke);
            var heart = MakeButton("♥", 36, delegate { center.SendText("❤️"); });
            heart.Left = S(64); heart.Top = S(10);
            heart.ForeColor = Color.DeepPink;
            new ToolTip().SetToolTip(heart, "Send a heart");
            bottom.Controls.Add(heart);
            input.Font = new Font("Segoe UI", 10.5f);
            input.Left = S(106); input.Top = S(13);
            input.Anchor = AnchorStyles.Left | AnchorStyles.Top | AnchorStyles.Right;
            input.MaxLength = 1000;
            input.KeyDown += delegate (object s, KeyEventArgs e)
            {
                if (e.KeyCode == Keys.Enter) { SendInput(); e.SuppressKeyPress = true; }
            };
            bottom.Controls.Add(input);
            var send = MakeButton("Send", 64, delegate { SendInput(); });
            send.Top = S(10);
            send.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            bottom.Controls.Add(send);
            bottom.Resize += delegate
            {
                send.Left = bottom.Width - send.Width - S(8);
                input.Width = Math.Max(S(40), send.Left - input.Left - S(6));
            };

            messages.Dock = DockStyle.Fill;
            messages.Retry += delegate (string id) { center.Retry(id); };
            chatPanel.Controls.Add(messages);
            chatPanel.Controls.Add(header);
            chatPanel.Controls.Add(bottom);
            messages.BringToFront();   // fill what the header and bottom bar leave
        }

        Label AddLabel(Control parent, string text, int y, int h, bool bold)
        {
            var l = new Label { Text = text, Left = 0, Top = S(y), Width = S(320), Height = S(h) };
            if (bold) l.Font = new Font("Segoe UI", 9.5f, FontStyle.Bold);
            parent.Controls.Add(l);
            return l;
        }

        void BuildPair(Bitmap faceImage)
        {
            pairPanel.Dock = DockStyle.Fill;
            pairPanel.AutoScroll = true;
            pairBox.Size = new Size(S(320), S(470));
            pairPanel.Controls.Add(pairBox);
            pairPanel.Resize += delegate
            {
                pairBox.Location = new Point(Math.Max(0, (pairPanel.ClientSize.Width - pairBox.Width) / 2),
                                             Math.Max(0, (pairPanel.ClientSize.Height - pairBox.Height) / 2));
            };

            var pic = new PictureBox { Left = S(128), Top = 0, Width = S(64), Height = S(64), SizeMode = PictureBoxSizeMode.Zoom };
            pic.Image = faceImage;
            pairBox.Controls.Add(pic);
            var title = AddLabel(pairBox, "Luci Chat", 70, 32, false);
            title.Font = new Font("Segoe UI", 15f, FontStyle.Bold);
            title.TextAlign = ContentAlignment.MiddleCenter;
            var sub = AddLabel(pairBox, "Link your Luci with your favourite person's Luci, on a Windows PC or a Mac. " +
                                        "Your notes are locked with your secret pairing code.", 104, 44, false);
            sub.ForeColor = Color.DimGray;
            sub.TextAlign = ContentAlignment.TopCenter;

            AddLabel(pairBox, "Your name", 160, 20, true);
            myNameBox.SetBounds(0, S(182), S(320), S(26));
            myNameBox.MaxLength = 40;
            pairBox.Controls.Add(myNameBox);

            AddLabel(pairBox, "Start a new link", 222, 20, true);
            createBtn.Text = "Create a pairing code";
            createBtn.FlatStyle = FlatStyle.System;
            createBtn.SetBounds(0, S(244), S(190), S(32));
            createBtn.Click += delegate { CreateClicked(); };
            pairBox.Controls.Add(createBtn);
            codeBox.ReadOnly = true;
            codeBox.BorderStyle = BorderStyle.None;
            codeBox.BackColor = Color.White;
            codeBox.Font = new Font("Consolas", 16f, FontStyle.Bold);
            codeBox.SetBounds(0, S(246), S(240), S(30));
            pairBox.Controls.Add(codeBox);
            copyBtn.Text = "Copy";
            copyBtn.FlatStyle = FlatStyle.System;
            copyBtn.SetBounds(S(246), S(244), S(74), S(32));
            copyBtn.Click += delegate { CopyCode(); };
            pairBox.Controls.Add(copyBtn);
            waitLabel.SetBounds(0, S(282), S(320), S(74));
            waitLabel.ForeColor = Color.DimGray;
            pairBox.Controls.Add(waitLabel);

            AddLabel(pairBox, "Got a code from someone?", 362, 20, true);
            joinBox.Font = new Font("Consolas", 11f);
            joinBox.SetBounds(0, S(386), S(232), S(26));
            joinBox.KeyDown += delegate (object s, KeyEventArgs e)
            {
                if (e.KeyCode == Keys.Enter) { JoinClicked(); e.SuppressKeyPress = true; }
            };
            pairBox.Controls.Add(joinBox);
            joinBtn.Text = "Join";
            joinBtn.FlatStyle = FlatStyle.System;
            joinBtn.SetBounds(S(240), S(384), S(80), S(30));
            joinBtn.Click += delegate { JoinClicked(); };
            pairBox.Controls.Add(joinBtn);
            errorLabel.SetBounds(0, S(424), S(320), S(36));
            errorLabel.ForeColor = Color.Firebrick;
            pairBox.Controls.Add(errorLabel);
        }

        // ---------------------------------------------------------------- refresh
        public void ShowAndFocus()
        {
            RefreshAll();
            if (!Visible) Show();
            if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
            Activate();
            BringToFront();
            if (chatPanel.Visible) input.Focus();
            else if (center.Code == null) myNameBox.Focus();
            else joinBox.Focus();
        }

        public void RefreshAll()
        {
            // the person who made the code waits on this page until the other Luci says hello
            bool pairing = center.Code == null || (center.IsCreator && !center.PartnerKnown);
            pairPanel.Visible = pairing;
            chatPanel.Visible = !pairing;
            if (myNameBox.Text.Length == 0)
            {
                string n = center.MyName;
                if (n.Length == 0) n = Environment.UserName;
                myNameBox.Text = n;
            }
            string code = center.Code;
            if (code != null && center.IsCreator)
            {
                createBtn.Visible = false;
                codeBox.Visible = copyBtn.Visible = true;
                codeBox.Text = code;
                waitLabel.Text = "Send this code to the person you want to chat with. On their Luci: right-click Luci, " +
                                 "choose Chat, paste it under \"Got a code\" and press Join.\r\n\r\nWaiting for their Luci to say hi...";
            }
            else
            {
                createBtn.Visible = true;
                codeBox.Visible = copyBtn.Visible = false;
                waitLabel.Text = "";
            }
            RefreshHeader();
            ReloadMessages();
        }

        public void RefreshHeader()
        {
            nameLabel.Text = center.PartnerKnown ? center.PartnerName : "Luci Chat";
            Color c;
            string text = center.Presence(out c);
            statusLabel.Text = "● " + text;
            statusLabel.ForeColor = c;
            Text = center.PartnerKnown ? "Luci Chat - " + center.PartnerName : "Luci Chat";
        }

        public void ReloadMessages()
        {
            messages.SetEntries(center.Entries);
        }

        // ---------------------------------------------------------------- actions
        void SendInput()
        {
            string t = input.Text;
            if (t.Trim().Length == 0) return;
            input.Text = "";
            center.SendText(t);
        }

        string TakeName()
        {
            string n = myNameBox.Text.Trim();
            if (n.Length == 0) { errorLabel.Text = "Type your name first."; myNameBox.Focus(); return null; }
            errorLabel.Text = "";
            return n;
        }

        void CreateClicked()
        {
            string n = TakeName();
            if (n == null) return;
            center.CreateCode(n);
            RefreshAll();
        }

        void CopyCode()
        {
            if (center.Code == null) return;
            try { Clipboard.SetText(center.Code); } catch { }
            copyBtn.Text = "Copied";
            var t = new Timer { Interval = 1500 };
            t.Tick += delegate { t.Stop(); t.Dispose(); copyBtn.Text = "Copy"; };
            t.Start();
        }

        void JoinClicked()
        {
            string n = TakeName();
            if (n == null) return;
            if (!center.Join(joinBox.Text, n))
            {
                errorLabel.Text = "That code doesn't look right: it has 16 letters and numbers.";
                return;
            }
            joinBox.Text = "";
            RefreshAll();
            input.Focus();
        }

        void ChangeName()
        {
            string n = Prompt("Your name", "This is the name the other Luci shows.", center.MyName);
            if (n != null && n.Trim().Length > 0) { center.MyName = n.Trim(); myNameBox.Text = n.Trim(); }
        }

        void ShowCode()
        {
            if (MessageBox.Show(this, (center.Code ?? "-") + "\r\n\r\nAnyone with this code can read and send notes on this link, " +
                                "so only share it with your person.\r\n\r\nCopy it?", "Your pairing code",
                                MessageBoxButtons.YesNo, MessageBoxIcon.Information) == DialogResult.Yes)
                CopyCode();
        }

        void Unlink()
        {
            if (MessageBox.Show(this, "This deletes the chat history on this computer. To chat again you'll need a new pairing code.",
                                "Unlink from " + center.PartnerName + "?", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) == DialogResult.OK)
                center.Unpair();
        }

        string Prompt(string title, string message, string value)
        {
            using (var f = new Form())
            {
                f.Text = title;
                f.Font = Font;
                f.FormBorderStyle = FormBorderStyle.FixedDialog;
                f.MinimizeBox = f.MaximizeBox = false;
                f.StartPosition = FormStartPosition.CenterParent;
                f.ClientSize = new Size(S(300), S(110));
                var l = new Label { Text = message, Left = S(12), Top = S(10), Width = S(276), Height = S(20) };
                var t = new TextBox { Text = value, Left = S(12), Top = S(34), Width = S(276), MaxLength = 40 };
                var ok = new Button { Text = "Save", DialogResult = DialogResult.OK, Left = S(132), Top = S(70), Width = S(75), Height = S(28) };
                var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, Left = S(213), Top = S(70), Width = S(75), Height = S(28) };
                f.Controls.AddRange(new Control[] { l, t, ok, cancel });
                f.AcceptButton = ok;
                f.CancelButton = cancel;
                return f.ShowDialog(this) == DialogResult.OK ? t.Text : null;
            }
        }
    }

    // ====================================================================== bubbles
    class MessagesPanel : ScrollableControl
    {
        class Item { public Rectangle Rect; public string Text; public int Style; public string Id; public Font Font; public Color Color; }
        // style: 0 mine, 1 theirs, 2 info pill, 3 time stamp, 4 status under my note
        readonly List<Item> items = new List<Item>();
        List<ChatEntry> entries = new List<ChatEntry>();
        readonly Font font = new Font("Segoe UI", 10.5f), small = new Font("Segoe UI", 8.5f);
        readonly float k;
        public event Action<string> Retry;

        static readonly Color MineColor = Color.FromArgb(79, 163, 227);       // Luci blue
        static readonly Color TheirsColor = Color.FromArgb(255, 217, 234);    // soft pink
        static readonly Color TheirsText = Color.FromArgb(64, 33, 51);
        const TextFormatFlags Flags = TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix | TextFormatFlags.TextBoxControl;

        public MessagesPanel()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            BackColor = Color.White;
            AutoScroll = true;
            using (Graphics g = Graphics.FromHwnd(IntPtr.Zero)) k = g.DpiX / 96f;
        }

        int S(double v) { return (int)Math.Round(v * k); }

        public void SetEntries(List<ChatEntry> list)
        {
            entries = new List<ChatEntry>(list);
            Relayout(true);
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            Relayout(true);
        }

        static string Stamp(double ts)
        {
            DateTime d = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(ts).ToLocalTime();
            if (d.Date == DateTime.Today) return "Today " + d.ToString("t");
            if (d.Date == DateTime.Today.AddDays(-1)) return "Yesterday " + d.ToString("t");
            return d.ToString("ddd d MMM, ") + d.ToString("t");
        }

        Size Measure(string text, Font f, int maxW)
        {
            return TextRenderer.MeasureText(text, f, new Size(maxW, int.MaxValue), Flags);
        }

        void Relayout(bool scrollToEnd)
        {
            items.Clear();
            int width = ClientSize.Width;
            if (width <= 0) return;
            int y = S(14);
            if (entries.Count == 0)
            {
                string s = "No notes yet. Say hi! Luci will carry it over.";
                Size z = Measure(s, small, width - S(40));
                items.Add(new Item { Rect = new Rectangle((width - z.Width) / 2, S(40), z.Width, z.Height), Text = s, Style = 3, Font = small, Color = Color.Gray });
                y = S(80);
            }
            int maxW = Math.Max(S(140), (int)(width * 0.72));
            double prevTs = 0;
            int prevMine = -1;
            foreach (ChatEntry e in entries)
            {
                if (e.Ts - prevTs > 900)
                {
                    string s = Stamp(e.Ts);
                    Size z = Measure(s, small, width);
                    if (y > S(14)) y += S(6);
                    items.Add(new Item { Rect = new Rectangle((width - z.Width) / 2, y, z.Width, z.Height), Text = s, Style = 3, Font = small, Color = Color.Gray });
                    y += z.Height + S(8);
                    prevMine = -1;
                }
                prevTs = e.Ts;
                if (e.Kind != "msg")
                {
                    Size z = Measure(e.Text, small, width - S(60));
                    var r = new Rectangle((width - z.Width - S(20)) / 2, y + S(2), z.Width + S(20), z.Height + S(8));
                    items.Add(new Item { Rect = r, Text = e.Text, Style = 2, Id = e.Id, Font = small, Color = Color.FromArgb(70, 70, 70) });
                    y = r.Bottom + S(8);
                    prevMine = -1;
                }
                else
                {
                    int mine = e.Mine ? 1 : 0;
                    if (prevMine >= 0 && prevMine != mine) y += S(6);
                    Size z = Measure(e.Text, font, maxW - S(24));
                    int bw = z.Width + S(24), bh = z.Height + S(14);
                    var r = new Rectangle(e.Mine ? width - S(12) - bw : S(12), y, bw, bh);
                    items.Add(new Item { Rect = r, Text = e.Text, Style = e.Mine ? 0 : 1, Id = e.Id, Font = font, Color = e.Mine ? Color.White : TheirsText });
                    y = r.Bottom + S(3);
                    prevMine = mine;
                }
                if (e.Mine && (e.Sending || e.Failed))
                {
                    string s = e.Failed ? "Not delivered - click to retry" : "Sending...";
                    Size z = Measure(s, small, width);
                    items.Add(new Item { Rect = new Rectangle(width - S(14) - z.Width, y, z.Width, z.Height), Text = s, Style = 4, Id = e.Id,
                                         Font = small, Color = e.Failed ? Color.Firebrick : Color.Gray });
                    y += z.Height + S(4);
                }
            }
            AutoScrollMinSize = new Size(0, y + S(12));
            if (scrollToEnd) AutoScrollPosition = new Point(0, AutoScrollMinSize.Height);
            Invalidate();
        }

        static GraphicsPath Rounded(Rectangle r, int radius)
        {
            int d = Math.Max(2, Math.Min(radius * 2, Math.Min(r.Width, r.Height)));
            var p = new GraphicsPath();
            p.AddArc(r.Left, r.Top, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Top, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.Left, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.Clear(BackColor);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Point off = AutoScrollPosition;
            foreach (Item it in items)
            {
                Rectangle r = it.Rect;
                r.Offset(off);
                if (!r.IntersectsWith(e.ClipRectangle)) continue;
                if (it.Style == 0 || it.Style == 1)
                {
                    using (GraphicsPath p = Rounded(r, S(15)))
                    using (var b = new SolidBrush(it.Style == 0 ? MineColor : TheirsColor)) g.FillPath(b, p);
                    TextRenderer.DrawText(g, it.Text, it.Font, Rectangle.FromLTRB(r.Left + S(12), r.Top + S(7), r.Right - S(12) + S(2), r.Bottom),
                                          it.Color, Flags);
                }
                else if (it.Style == 2)
                {
                    using (GraphicsPath p = Rounded(r, r.Height / 2))
                    using (var b = new SolidBrush(Color.FromArgb(238, 238, 240))) g.FillPath(b, p);
                    TextRenderer.DrawText(g, it.Text, it.Font, Rectangle.FromLTRB(r.Left + S(10), r.Top + S(4), r.Right, r.Bottom), it.Color, Flags);
                }
                else
                {
                    TextRenderer.DrawText(g, it.Text, it.Font, new Rectangle(r.Left, r.Top, r.Width + S(2), r.Height), it.Color, Flags);
                }
            }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            Point p = new Point(e.X - AutoScrollPosition.X, e.Y - AutoScrollPosition.Y);
            foreach (Item it in items)
            {
                if (!it.Rect.Contains(p)) continue;
                if (it.Style == 4 && e.Button == MouseButtons.Left && Retry != null) Retry(it.Id);
                else if (it.Style <= 1 && e.Button == MouseButtons.Right)
                {
                    string text = it.Text;
                    var m = new ContextMenuStrip();
                    m.Items.Add("Copy", null, delegate { try { Clipboard.SetText(text); } catch { } });
                    m.Show(this, e.Location);
                }
                return;
            }
        }
    }

    // ====================================================================== Luci's side
    partial class PetForm
    {
        ChatCenter chat;
        ToolStripMenuItem chatItem;
        const int HOTKEY_CHAT = 2;

        bool mailActive, mailIncoming, petHidden;
        int mailStage;
        double mailT, mailHomeX, mailExitX, mailGround, mailL, mailR;
        readonly List<string[]> mailQueue = new List<string[]>();   // {from, text}
        BubbleWindow bubble;
        double bubbleUntil;

        public Icon AppIcon { get { return tray != null ? tray.Icon : null; } }

        /// Luci's face cut straight from the sprite sheet, crisp at any size
        public Bitmap Face(int px)
        {
            var bmp = new Bitmap(px, px, PixelFormat.Format32bppArgb);
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.InterpolationMode = InterpolationMode.NearestNeighbor;
                g.PixelOffsetMode = PixelOffsetMode.Half;
                g.DrawImage(sheet, new Rectangle(0, 0, px, px), new Rectangle(10, 12, 36, 36), GraphicsUnit.Pixel);
            }
            return bmp;
        }

        bool CanStartMail
        {
            get
            {
                return !mailActive && mode != Mode.Air && mode != Mode.Drag && mode != Mode.Mail;
            }
        }

        bool Free { get { return mode != Mode.Air && mode != Mode.Drag && !mailActive; } }

        public void OpenChat() { chat.OpenWindow(); }

        public void OnChatUnreadChanged()
        {
            if (chat == null || chatItem == null) return;
            int n = chat.Unread;
            chatItem.Text = (chat.PartnerKnown ? "Chat with " + chat.PartnerName : "Chat...") + (n > 0 ? "  (" + n + " new)" : "");
            string tip = n > 0 ? "Luci - " + n + " new note" + (n > 1 ? "s" : "") : "Luci";
            tray.Text = tip.Length > 63 ? tip.Substring(0, 63) : tip;
        }

        public void OnChatMessage(string from, string text, bool quiet)
        {
            if (quiet)
            {
                if (Free) StartJump(0, 14 * scale, mode == Mode.Sleep ? Mode.Idle : mode);
                return;
            }
            System.Media.SystemSounds.Asterisk.Play();
            if (hiddenForFullscreen)
                tray.ShowBalloonTip(5000, from, text.Length > 200 ? text.Substring(0, 200) : text, ToolTipIcon.None);
            mailQueue.Add(new[] { from, text });
            if (mailActive && mailIncoming && mailStage < 3) return;   // already on the way with the earlier one
            if (CanStartMail) StartMail(true);
        }

        public void OnChatPoked(string name)
        {
            System.Media.SystemSounds.Exclamation.Play();
            ShowBubble("", name + " poked you!", 6);
            if (Free) { playOverride = 2; StartJump(0, 46 * scale, Mode.Play); }
        }

        public void OnChatPokeSent()
        {
            if (Free) StartJump(0, 18 * scale, Mode.Idle);
        }

        public void OnChatSent()
        {
            if (CanStartMail) StartMail(false);
        }

        public void OnChatPartnerJoined(string name)
        {
            OnChatUnreadChanged();
            ShowBubble("", "♥ " + name + " is linked with me now!", 8);
            if (Free) { playOverride = 2.5; StartJump(0, 34 * scale, Mode.Play); }
        }

        // sending: run off the nearest screen edge holding the envelope, come back empty-handed.
        // receiving: pop off-screen, come back holding the envelope, hop, then show the note.
        void StartMail(bool incoming)
        {
            double L, R, ground; Rectangle work;
            Area(out L, out R, out ground, out work);
            mailActive = true;
            mailIncoming = incoming;
            mailStage = 0;
            mailT = clock.Elapsed.TotalSeconds;
            mailHomeX = fx;
            mailGround = ground;
            mailL = L; mailR = R;
            bool goLeft = fx - work.Left < work.Right - fx;
            mailExitX = goLeft ? work.Left - 34 * scale : work.Right + 34 * scale;
            if (carry == null) carry = new CarryWindow();
            carry.SetImage(MakeEnvelope(20 * scale), 20 * scale);
            carrying = !incoming;
            EnterMode(Mode.Mail);
        }

        void StepMail(double dt, double now)
        {
            fy = mailGround;
            if (now - mailT > 15) { FinishMail(); EnterMode(Mode.Idle); return; }   // never get stuck
            switch (mailStage)
            {
                case 0:   // off the edge
                    dir = mailExitX > fx ? 1 : -1;
                    SetAnimIf("run");
                    fx += dir * Math.Min(Math.Abs(mailExitX - fx), RunSpeed * dt);
                    if (Math.Abs(mailExitX - fx) < 1)
                    {
                        mailStage = 1; mailT = now;
                        petHidden = true;
                        carrying = false;
                        if (carry != null) carry.HideCarry();
                    }
                    break;
                case 1:   // out of sight, at the post office
                    if (now - mailT > (mailIncoming ? 0.9 : 1.5))
                    {
                        mailStage = 2; mailT = now;
                        petHidden = false;
                        carrying = mailIncoming;
                    }
                    break;
                case 2:   // back home
                {
                    double tx = Math.Max(mailL, Math.Min(mailR, mailHomeX));
                    dir = tx > fx ? 1 : -1;
                    SetAnimIf(mailIncoming ? "run" : "walk");
                    fx += dir * Math.Min(Math.Abs(tx - fx), (mailIncoming ? RunSpeed : WalkSpeed * 2) * dt);
                    if (Math.Abs(tx - fx) < 1)
                    {
                        mailStage = 3;
                        StartJump(0, 22 * scale, Mode.Mail);   // ta-da!
                    }
                    break;
                }
                default:
                {
                    bool incoming = mailIncoming;
                    FinishMail();
                    playOverride = incoming ? 2.5 : 1.2;
                    EnterMode(Mode.Play);
                    break;
                }
            }
        }

        void FinishMail()
        {
            if (!mailActive) return;
            mailActive = false;
            petHidden = false;
            carrying = false;
            if (carry != null) carry.HideCarry();
            if (mailIncoming && mailQueue.Count > 0)
            {
                string[] last = mailQueue[mailQueue.Count - 1];
                int more = mailQueue.Count - 1;
                mailQueue.Clear();
                string body = last[1].Length > 120 ? last[1].Substring(0, 117) + "..." : last[1];
                ShowBubble(last[0] + (more > 0 ? "  (+" + more + " more)" : ""), body, 12);
            }
        }

        void ShowBubble(string title, string body, double seconds)
        {
            if (bubble == null)
            {
                bubble = new BubbleWindow();
                bubble.Clicked += delegate { bubbleUntil = 0; bubble.HideBubble(); OpenChat(); };
            }
            bubble.SetText(title, body, "click to open chat", scale);
            bubbleUntil = clock.Elapsed.TotalSeconds + seconds;
            UpdateBubble();
        }

        void UpdateBubble()
        {
            if (bubble == null) return;
            if (clock.Elapsed.TotalSeconds > bubbleUntil || petHidden || hiddenForFullscreen) { bubble.HideBubble(); return; }
            Rectangle work = Screen.FromPoint(new Point((int)fx, (int)(fy - 20 * scale))).WorkingArea;
            int w = bubble.BubbleWidth, h = bubble.BubbleHeight;
            int headTop = (int)(fy - 44 * scale);
            int x = (int)Math.Max(work.Left + 4, Math.Min(work.Right - w - 4, fx - w / 2.0));
            int y = Math.Max(work.Top + 4, headTop - h - 2);
            bubble.Place(x, y, (int)fx - x);
        }

        /// a tiny pixel-art envelope with a heart seal
        static Bitmap MakeEnvelope(int px)
        {
            string[] rows = {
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
            };
            var colors = new Dictionary<char, Color> {
                { 'O', Color.FromArgb(46, 89, 122) }, { 'W', Color.FromArgb(255, 250, 240) },
                { 'F', Color.FromArgb(209, 194, 179) }, { 'H', Color.FromArgb(255, 84, 135) },
            };
            var bmp = new Bitmap(px, px, PixelFormat.Format32bppArgb);
            double cell = px / 14.0;
            double top = (14 - rows.Length) * cell / 2;
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.Clear(Color.Transparent);
                for (int y = 0; y < rows.Length; y++)
                    for (int x = 0; x < 14; x++)
                        using (var b = new SolidBrush(colors[rows[y][x]]))
                            g.FillRectangle(b, (float)(x * cell), (float)(top + y * cell), (float)cell + 0.5f, (float)cell + 0.5f);
            }
            return bmp;
        }

        // A clickable, per-pixel transparent speech bubble that never takes focus.
        class BubbleWindow : Form
        {
            IntPtr hbmp = IntPtr.Zero;
            Bitmap art;
            string title = "", body = "", hint = "";
            int scaleNow = 2, lastX = int.MinValue, lastY, lastTail = -1;
            bool shown;
            public int BubbleWidth, BubbleHeight;
            public event Action Clicked;

            public BubbleWindow()
            {
                FormBorderStyle = FormBorderStyle.None;
                ShowInTaskbar = false;
                StartPosition = FormStartPosition.Manual;
                TopMost = true;
                Cursor = Cursors.Hand;
            }

            protected override CreateParams CreateParams
            {
                get
                {
                    CreateParams cp = base.CreateParams;
                    cp.ExStyle |= WS_EX_LAYERED | WS_EX_TOOLWINDOW | WS_EX_TOPMOST | WS_EX_NOACTIVATE;
                    return cp;
                }
            }
            protected override bool ShowWithoutActivation { get { return true; } }
            protected override void OnPaintBackground(PaintEventArgs e) { }
            protected override void OnMouseDown(MouseEventArgs e) { if (Clicked != null) Clicked(); }

            // sizes in pixels, following Luci's own size (which already includes the screen's DPI)
            static Font TitleFont(float k) { return new Font("Segoe UI", 12f * k, FontStyle.Bold, GraphicsUnit.Pixel); }
            static Font BodyFont(float k) { return new Font("Segoe UI", 13.5f * k, FontStyle.Regular, GraphicsUnit.Pixel); }
            static Font HintFont(float k) { return new Font("Segoe UI", 10f * k, FontStyle.Regular, GraphicsUnit.Pixel); }

            public void SetText(string title, string body, string hint, int petScale)
            {
                this.title = title; this.body = body; this.hint = hint;
                scaleNow = Math.Max(1, petScale);
                float k = scaleNow / 2f;
                using (Font tf = TitleFont(k), bf = BodyFont(k), hf = HintFont(k))
                {
                    int maxW = (int)(230 * k);
                    Size t = title.Length > 0 ? TextRenderer.MeasureText(title, tf, new Size(maxW, 1000), TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix) : Size.Empty;
                    Size b = TextRenderer.MeasureText(body, bf, new Size(maxW, 1000), TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix);
                    Size h = TextRenderer.MeasureText(hint, hf, new Size(maxW, 1000), TextFormatFlags.NoPrefix);
                    BubbleWidth = Math.Max((int)(90 * k), Math.Max(t.Width, Math.Max(b.Width, h.Width)) + (int)(22 * k));
                    BubbleHeight = t.Height + b.Height + h.Height + (int)(16 * k) + (int)(9 * k);
                }
                lastTail = -1;
            }

            void Draw(int tailX)
            {
                float k = scaleNow / 2f;
                int w = BubbleWidth, h = BubbleHeight, tailH = (int)(9 * k);
                if (art != null) art.Dispose();
                art = new Bitmap(w, h, PixelFormat.Format32bppArgb);
                var bodyRect = new Rectangle(1, 1, w - 3, h - tailH - 2);
                int tx = Math.Max((int)(16 * k), Math.Min(w - (int)(16 * k), tailX));
                using (Graphics g = Graphics.FromImage(art))
                {
                    g.Clear(Color.Transparent);
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    using (var path = new GraphicsPath())
                    {
                        int d = (int)(20 * k);
                        path.AddArc(bodyRect.Left, bodyRect.Top, d, d, 180, 90);
                        path.AddArc(bodyRect.Right - d, bodyRect.Top, d, d, 270, 90);
                        path.AddArc(bodyRect.Right - d, bodyRect.Bottom - d, d, d, 0, 90);
                        path.AddLine(tx + 7 * k, bodyRect.Bottom, tx, h - 2);
                        path.AddLine(tx, h - 2, tx - 7 * k, bodyRect.Bottom);
                        path.AddArc(bodyRect.Left, bodyRect.Bottom - d, d, d, 90, 90);
                        path.CloseFigure();
                        g.FillPath(Brushes.White, path);
                        using (var pen = new Pen(Color.FromArgb(46, 89, 122), Math.Max(1.5f, 1.5f * k))) g.DrawPath(pen, path);
                    }
                }
                // GDI text (it handles emoji and font fallback) writes zero alpha, so draw it
                // on an opaque copy and stamp the alpha back in afterwards
                using (Graphics g = Graphics.FromImage(art))
                using (Font tf = TitleFont(k), bf = BodyFont(k), hf = HintFont(k))
                {
                    Color dark = Color.FromArgb(38, 51, 69);
                    int x = (int)(11 * k), y = (int)(8 * k), maxW = w - (int)(20 * k);
                    var flags = TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix;
                    if (title.Length > 0)
                    {
                        Size t = TextRenderer.MeasureText(title, tf, new Size(maxW, 1000), flags);
                        TextRenderer.DrawText(g, title, tf, new Rectangle(x, y, maxW, t.Height), dark, Color.White, flags);
                        y += t.Height;
                    }
                    Size b = TextRenderer.MeasureText(body, bf, new Size(maxW, 1000), flags);
                    TextRenderer.DrawText(g, body, bf, new Rectangle(x, y, maxW, b.Height), dark, Color.White, flags);
                    y += b.Height;
                    TextRenderer.DrawText(g, hint, hf, new Rectangle(x, y, maxW, 100), Color.Gray, Color.White, TextFormatFlags.NoPrefix);
                }
                FixAlpha(art, Rectangle.Inflate(bodyRect, -(int)(6 * k), -(int)(6 * k)));
                if (hbmp != IntPtr.Zero) DeleteObject(hbmp);
                hbmp = ToPremultipliedDib(art);
            }

            static void FixAlpha(Bitmap b, Rectangle inner)
            {
                BitmapData data = b.LockBits(new Rectangle(0, 0, b.Width, b.Height), ImageLockMode.ReadWrite, PixelFormat.Format32bppArgb);
                try
                {
                    var px = new byte[data.Stride * b.Height];
                    Marshal.Copy(data.Scan0, px, 0, px.Length);
                    for (int y = Math.Max(0, inner.Top); y < Math.Min(b.Height, inner.Bottom); y++)
                        for (int x = Math.Max(0, inner.Left); x < Math.Min(b.Width, inner.Right); x++)
                            px[y * data.Stride + x * 4 + 3] = 255;
                    Marshal.Copy(px, 0, data.Scan0, px.Length);
                }
                finally { b.UnlockBits(data); }
            }

            public void Place(int x, int y, int tailX)
            {
                if (tailX != lastTail || hbmp == IntPtr.Zero) { Draw(tailX); lastTail = tailX; lastX = int.MinValue; }
                if (!shown) { Show(); shown = true; }
                if (x == lastX && y == lastY) return;
                lastX = x; lastY = y;
                IntPtr screenDc = GetDC(IntPtr.Zero);
                IntPtr memDc = CreateCompatibleDC(screenDc);
                IntPtr old = SelectObject(memDc, hbmp);
                var dst = new POINT(x, y);
                var sz = new SIZE(BubbleWidth, BubbleHeight);
                var src = new POINT(0, 0);
                var blend = new BLENDFUNCTION { BlendOp = 0, BlendFlags = 0, SourceConstantAlpha = 255, AlphaFormat = 1 };
                UpdateLayeredWindow(Handle, screenDc, ref dst, ref sz, memDc, ref src, 0, ref blend, ULW_ALPHA);
                SelectObject(memDc, old);
                DeleteDC(memDc);
                ReleaseDC(IntPtr.Zero, screenDc);
                ShowWindow(Handle, 4);   // SW_SHOWNOACTIVATE
            }

            public void HideBubble()
            {
                if (shown && lastX != int.MinValue) ShowWindow(Handle, 0);   // SW_HIDE
                lastX = int.MinValue;
            }
        }
    }
}
