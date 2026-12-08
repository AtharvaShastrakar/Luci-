// "Find a file" window for Luci (Windows).
//
// Searches file and folder names with the Windows Search index (the same one the Start
// menu uses), so results are instant. If the index isn't available it falls back to
// walking your user folders (Desktop, Documents, Downloads, ...).
//
// Keys: type to search · Enter opens · Ctrl+Enter shows in folder · Down moves into the
// list · Esc closes.

using System;
using System.Collections.Generic;
using System.Data.OleDb;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Threading;
using System.Windows.Forms;

namespace Luci
{
    class FinderForm : Form
    {
        const int MaxResults = 40;

        readonly PetForm pet;
        readonly TextBox box = new TextBox();
        readonly ListView list = new ListView();
        readonly Label status = new Label();
        readonly Button openBtn = new Button(), showBtn = new Button();
        readonly System.Windows.Forms.Timer debounce = new System.Windows.Forms.Timer();
        int queryId;

        public FinderForm(PetForm pet)
        {
            this.pet = pet;
            Text = "Find a file";
            FormBorderStyle = FormBorderStyle.FixedToolWindow;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            KeyPreview = true;
            ClientSize = new Size(480, 340);
            Font = new Font("Segoe UI", 9f);

            box.Dock = DockStyle.Top;
            box.Font = new Font("Segoe UI", 12f);

            list.Dock = DockStyle.Fill;
            list.View = View.Details;
            list.FullRowSelect = true;
            list.MultiSelect = false;
            list.HideSelection = false;
            list.HeaderStyle = ColumnHeaderStyle.Nonclickable;
            list.Columns.Add("Name", 190);
            list.Columns.Add("Folder", 270);

            var buttons = new FlowLayoutPanel();
            buttons.Dock = DockStyle.Bottom;
            buttons.FlowDirection = FlowDirection.RightToLeft;
            buttons.Height = 36;
            buttons.Padding = new Padding(4);
            openBtn.Text = "Fetch it!";
            openBtn.Width = 90;
            showBtn.Text = "Show in folder";
            showBtn.Width = 120;
            buttons.Controls.Add(openBtn);
            buttons.Controls.Add(showBtn);

            status.Dock = DockStyle.Bottom;
            status.Height = 22;
            status.Padding = new Padding(6, 4, 0, 0);
            status.ForeColor = Color.DimGray;
            status.Text = "Type part of a file or folder name.";

            Controls.Add(list);
            Controls.Add(status);
            Controls.Add(buttons);
            Controls.Add(box);
            list.BringToFront(); // fill the space left by the docked controls

            debounce.Interval = 250;
            debounce.Tick += delegate { debounce.Stop(); RunSearch(); };
            box.TextChanged += delegate { debounce.Stop(); debounce.Start(); };
            box.KeyDown += OnBoxKey;
            list.KeyDown += OnListKey;
            list.DoubleClick += delegate { OpenSelected(false); };
            openBtn.Click += delegate { OpenSelected(false); };
            showBtn.Click += delegate { OpenSelected(true); };
        }

        /// put the window just above the penguin, kept on its screen
        public void PlaceAbove(Point petHead)
        {
            Rectangle wa = Screen.FromPoint(petHead).WorkingArea;
            int x = petHead.X - Width / 2;
            int y = petHead.Y - Height - 10;
            x = Math.Max(wa.Left, Math.Min(wa.Right - Width, x));
            y = Math.Max(wa.Top, Math.Min(wa.Bottom - Height, y));
            Location = new Point(x, y);
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            Activate();
            BringToFront();
            box.Focus();
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            queryId++;          // drop any search still running
            debounce.Stop();
            pet.OnFinderClosed();
            base.OnFormClosed(e);
        }

        void OnBoxKey(object sender, KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Enter) { OpenSelected(e.Control); e.SuppressKeyPress = true; }
            else if (e.KeyCode == Keys.Down && list.Items.Count > 0)
            {
                list.Focus();
                list.Items[0].Selected = true;
                list.Items[0].Focused = true;
                e.Handled = true;
            }
            else if (e.KeyCode == Keys.Escape) { Close(); e.SuppressKeyPress = true; }
        }

        void OnListKey(object sender, KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Enter) { OpenSelected(e.Control); e.SuppressKeyPress = true; }
            else if (e.KeyCode == Keys.Escape) { Close(); e.SuppressKeyPress = true; }
            else if (e.KeyCode == Keys.Up && list.SelectedIndices.Count > 0 && list.SelectedIndices[0] == 0) { box.Focus(); e.Handled = true; }
        }

        void OpenSelected(bool reveal)
        {
            ListViewItem item = list.SelectedItems.Count > 0 ? list.SelectedItems[0] : (list.Items.Count > 0 ? list.Items[0] : null);
            if (item == null) return;
            string path = (string)item.Tag;
            try
            {
                if (reveal) { Process.Start("explorer.exe", "/select,\"" + path + "\""); pet.OnFileOpened(); }
                else { pet.Fetch(path); Close(); }   // Luci runs to Explorer, grabs it and opens it
            }
            catch (Exception ex)
            {
                status.Text = "Couldn't open it: " + ex.Message;
            }
        }

        void RunSearch()
        {
            string term = box.Text.Trim();
            int id = ++queryId;
            list.Items.Clear();
            if (term.Length == 0)
            {
                status.Text = "Type part of a file or folder name.";
                pet.OnFinderIdle();
                return;
            }
            status.Text = "Searching...";
            pet.OnSearchStarted();
            ThreadPool.QueueUserWorkItem(delegate
            {
                List<string> found;
                bool usedIndex = true;
                try { found = SearchIndex(term); }
                catch
                {
                    usedIndex = false;
                    found = SearchFolders(term, id);
                }
                if (IsDisposed || id != queryId) return;
                try { BeginInvoke((MethodInvoker)delegate { ShowResults(id, found, usedIndex); }); }
                catch (InvalidOperationException) { } // window closed meanwhile
            });
        }

        void ShowResults(int id, List<string> found, bool usedIndex)
        {
            if (id != queryId || IsDisposed) return;
            list.BeginUpdate();
            list.Items.Clear();
            foreach (string path in found)
            {
                string name = Path.GetFileName(path.TrimEnd('\\'));
                if (Directory.Exists(path)) name += "\\";
                var item = new ListViewItem(new[] { name, Path.GetDirectoryName(path) ?? "" });
                item.Tag = path;
                item.ToolTipText = path;
                list.Items.Add(item);
            }
            list.EndUpdate();
            if (list.Items.Count > 0) list.Items[0].Selected = true;
            status.Text = found.Count == 0 ? "No matches. Luci looked everywhere!"
                : found.Count + (found.Count >= MaxResults ? "+" : "") + " found" + (usedIndex ? "" : " (searched your user folders)");
            pet.OnSearchFinished(found.Count);
        }

        // ---- Windows Search index -------------------------------------------------------
        static List<string> SearchIndex(string term)
        {
            var conds = new List<string>();
            foreach (string w in term.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string safe = w.Replace("'", "''").Replace("%", "").Replace("_", "");
                if (safe.Length > 0) conds.Add("System.FileName LIKE '%" + safe + "%'");
            }
            var results = new List<string>();
            if (conds.Count == 0) return results;
            string sql = "SELECT TOP " + MaxResults + " System.ItemPathDisplay FROM SystemIndex " +
                         "WHERE SCOPE='file:' AND " + string.Join(" AND ", conds.ToArray()) +
                         " ORDER BY System.DateModified DESC";
            using (var conn = new OleDbConnection("Provider=Search.CollatorDSO;Extended Properties='Application=Windows';"))
            {
                conn.Open();
                using (var cmd = new OleDbCommand(sql, conn))
                using (OleDbDataReader r = cmd.ExecuteReader())
                {
                    while (r.Read())
                        if (!r.IsDBNull(0)) results.Add(r.GetValue(0).ToString());
                }
            }
            return results;
        }

        // ---- fallback: walk the user's own folders --------------------------------------
        List<string> SearchFolders(string term, int id)
        {
            string[] words = term.ToLowerInvariant().Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            var results = new List<string>();
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var roots = new List<string> {
                Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
                Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                Path.Combine(home, "Downloads"),
                Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
                Environment.GetFolderPath(Environment.SpecialFolder.MyMusic),
                Environment.GetFolderPath(Environment.SpecialFolder.MyVideos),
                home,
            };
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var queue = new Queue<string>();
            foreach (string r in roots) if (!string.IsNullOrEmpty(r) && Directory.Exists(r) && seen.Add(r)) queue.Enqueue(r);
            var deadline = DateTime.UtcNow.AddSeconds(6);

            while (queue.Count > 0 && results.Count < MaxResults && DateTime.UtcNow < deadline && id == queryId)
            {
                string dir = queue.Dequeue();
                string[] entries;
                try { entries = Directory.GetFileSystemEntries(dir); } catch { continue; }
                foreach (string e in entries)
                {
                    string name = Path.GetFileName(e);
                    if (name.StartsWith(".") || name == "AppData" || name == "node_modules") continue;
                    bool isDir = Directory.Exists(e);
                    if (isDir)
                    {
                        try { if ((File.GetAttributes(e) & (FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint)) != 0) continue; }
                        catch { continue; }
                        if (seen.Add(e)) queue.Enqueue(e);
                    }
                    string lower = name.ToLowerInvariant();
                    bool all = true;
                    foreach (string w in words) if (!lower.Contains(w)) { all = false; break; }
                    if (all) { results.Add(e); if (results.Count >= MaxResults) break; }
                }
            }
            return results;
        }
    }
}
