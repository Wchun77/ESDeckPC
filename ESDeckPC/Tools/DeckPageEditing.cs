using System;
using System.Collections.Generic;
using System.IO;
using System.Windows.Forms;

namespace ESDeckPC
{
    /// <summary>
    /// Button editing on a DeckPreviewPanel, shared by the Deck and Mix
    /// editors: add / edit / remove a button (FormDeckButtonEditor), test-run
    /// one on click, move one to another page, make launch buttons of files
    /// dropped from Explorer. The owner gives the pages
    /// buttons can move between and which of them is shown; after any change
    /// the preview is redrawn and PagesChanged fires (button counts, names).
    /// </summary>
    internal sealed class DeckPageEditing
    {
        private readonly IWin32Window _owner;
        private readonly DeckPreviewPanel _preview;
        private readonly Func<IList<DeckPage>> _pages;
        private readonly Func<int> _current;
        private readonly Func<string> _bgDir;
        private readonly Func<string> _iconsDir;

        /// <summary>A page's buttons changed (added / removed / moved / edited).</summary>
        public event EventHandler PagesChanged;

        /// <param name="pages">Pages a button can be moved to (the shown one among them).</param>
        /// <param name="current">Index of the shown page in pages, -1 when none.</param>
        public DeckPageEditing(IWin32Window owner, DeckPreviewPanel preview,
                               Func<IList<DeckPage>> pages, Func<int> current,
                               Func<string> backgroundsDir, Func<string> iconsDir)
        {
            _owner = owner;
            _preview = preview;
            _pages = pages;
            _current = current;
            _bgDir = backgroundsDir;
            _iconsDir = iconsDir;

            _preview.EditButtonRequested += (s, btnIdx) => EditButton(btnIdx);
            _preview.AddButtonRequested += (s, e) => AddButton();
            _preview.ClearButtonRequested += (s, btnIdx) => RemoveButton(btnIdx);
            _preview.ReorderCompleted += (s, e) => Changed();
            _preview.ButtonClicked += (s, btnIdx) => RunButton(btnIdx);
            _preview.MoveButtonRequested += (s, e) => MoveButton(_current(), e.ButtonIndex, e.TargetPage);
            _preview.MoveHiddenRequested += (s, target) => MoveHiddenButtons(_current(), target);
            _preview.FilesDropped += (s, files) => AddDroppedFiles(files);
        }

        private DeckPage Page(int idx)
        {
            var pages = _pages();
            return pages != null && idx >= 0 && idx < pages.Count ? pages[idx] : null;
        }

        private DeckPage CurrentPage => Page(_current());

        /// <summary>Redraw the shown page.</summary>
        public void ShowCurrent()
        {
            var page = CurrentPage;
            if (page != null) _preview.SetPage(page, _bgDir(), _iconsDir());
        }

        private void Changed()
        {
            SyncMoveTargets();
            PagesChanged?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>Page names / full flags for the preview's Move to Page menu.</summary>
        public void SyncMoveTargets()
        {
            var names = new List<string>();
            var full = new List<bool>();
            foreach (var pg in _pages() ?? new List<DeckPage>())
            {
                names.Add(pg.Name);
                full.Add(pg.Buttons.Count >= DeckPreviewPanel.MaxButtons);
            }
            _preview.MoveTargetNames = names;
            _preview.MoveTargetFull = full;
            _preview.CurrentPageIndex = _current();
        }

        /// <summary>Whether a button of page from can be dropped on page to.</summary>
        public bool CanMoveTo(int from, int to)
        {
            var dst = Page(to);
            return dst != null && to != from && dst.Buttons.Count < DeckPreviewPanel.MaxButtons;
        }

        // ------------------------------------------------------------------
        // Button editor
        // ------------------------------------------------------------------

        private void EditButton(int btnIdx)
        {
            var page = CurrentPage;
            if (page == null || btnIdx < 0 || btnIdx >= page.Buttons.Count) return;
            using (var dlg = new FormDeckButtonEditor(page.Buttons[btnIdx], false, _iconsDir()))
            {
                if (dlg.ShowDialog(_owner) != DialogResult.OK) return;
            }
            ShowCurrent();
            Changed();
        }

        private void AddButton()
        {
            var page = CurrentPage;
            if (page == null || page.Buttons.Count >= DeckPreviewPanel.MaxButtons) return;   // menu item is disabled anyway
            var newBtn = new DeckButton { Label = "", Action = "launch" };
            page.Buttons.Add(newBtn);

            int newIdx = page.Buttons.Count - 1;
            using (var dlg = new FormDeckButtonEditor(newBtn, true, _iconsDir()))
            {
                if (dlg.ShowDialog(_owner) != DialogResult.OK)
                {
                    // User cancelled: remove the button that was tentatively added
                    page.Buttons.RemoveAt(newIdx);
                    return;
                }
            }
            ShowCurrent();
            Changed();
        }

        /// <summary>
        /// Files / folders / shortcuts dropped from Explorer -> one launch
        /// button each at the end of the shown page: label = the name, icon =
        /// what Explorer shows for it, saved as a 100 x 100 PNG in
        /// assets\icons (no icons folder known: label only).
        /// </summary>
        private void AddDroppedFiles(string[] files)
        {
            var page = CurrentPage;
            if (page == null || files == null || files.Length == 0) return;
            int room = DeckPreviewPanel.MaxButtons - page.Buttons.Count;
            if (room <= 0)
            {
                MessageBox.Show(_owner, $"This page is full ({DeckPreviewPanel.MaxButtons} buttons).",
                                "ESDeck PC", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            string iconsDir = _iconsDir();
            var problems = new List<string>();
            int added = 0;
            Cursor.Current = Cursors.WaitCursor;
            try
            {
                foreach (var dropped in files)
                {
                    if (added >= room) break;
                    string target = ShellIcon.ResolveShortcut(dropped);
                    string label = ShellIcon.LabelFor(target);
                    var btn = new DeckButton { Label = label, Action = "launch", Target = target, Icon = "" };

                    if (!string.IsNullOrEmpty(iconsDir))
                    {
                        try
                        {
                            using (var icon = ShellIcon.Get(target))
                            {
                                if (icon != null) btn.Icon = ShellIcon.SavePng(icon, iconsDir, label);
                                else problems.Add($"{label}: no icon");
                            }
                        }
                        catch (Exception ex) { problems.Add($"{label}: icon not saved ({ex.Message})"); }
                    }
                    page.Buttons.Add(btn);
                    added++;
                }
            }
            finally { Cursor.Current = Cursors.Default; }

            if (added > 0)
            {
                ShowCurrent();
                Changed();
            }
            if (files.Length > added)
                problems.Add($"{files.Length - added} left out: the page is full");
            if (string.IsNullOrEmpty(iconsDir))
                problems.Add("SD card folder unknown -- buttons added without icons");
            if (problems.Count > 0)
                MessageBox.Show(_owner, string.Join("\n", problems), "ESDeck PC",
                                MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        private void RemoveButton(int btnIdx)
        {
            var page = CurrentPage;
            if (page == null || btnIdx < 0 || btnIdx >= page.Buttons.Count) return;

            var result = MessageBox.Show(_owner,
                $"Remove button \"{page.Buttons[btnIdx].Label}\"?", "ESDeck PC",
                MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
            if (result != DialogResult.Yes) return;

            page.Buttons.RemoveAt(btnIdx);
            ShowCurrent();
            Changed();
        }

        /// <summary>Click in the preview: run what the PC can run right here.</summary>
        private void RunButton(int btnIdx)
        {
            var page = CurrentPage;
            if (page == null || btnIdx < 0 || btnIdx >= page.Buttons.Count) return;

            var button = page.Buttons[btnIdx];
            string action = button.Action?.ToLower();

            switch (action)
            {
                case "launch":
                case "media":
                case "discord":
                case "mouse_click":
                    string result = ActionExecutor.Run(button);
                    if (result != null && result.Contains("failed"))
                    {
                        MessageBox.Show(_owner, result, "Action failed",
                            MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    }
                    break;

                case "hotkey":
                case "sequence":
                case "scroll":
                case "text":
                case "paste":
                case "power":
                    MessageBox.Show(_owner,
                        $"Action \"{button.Action}\" is not supported in preview mode.",
                        "Not supported",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Information);
                    break;

                default:
                    if (!string.IsNullOrEmpty(action))
                    {
                        MessageBox.Show(_owner,
                            $"Unknown action \"{button.Action}\".",
                            "Not supported",
                            MessageBoxButtons.OK,
                            MessageBoxIcon.Information);
                    }
                    break;
            }
        }

        // ------------------------------------------------------------------
        // Moving buttons to another page: right-click > Move to Page, or
        // dragged onto a sidebar page (the owner's DragOutside). It goes to
        // the end of that page; the shown page stays shown.
        // ------------------------------------------------------------------

        public void MoveButton(int fromPage, int btnIdx, int toPage)
        {
            var src = Page(fromPage);
            if (src == null || !CanMoveTo(fromPage, toPage)) return;
            if (btnIdx < 0 || btnIdx >= src.Buttons.Count) return;

            var btn = src.Buttons[btnIdx];
            src.Buttons.RemoveAt(btnIdx);
            Page(toPage).Buttons.Add(btn);
            ShowCurrent();
            Changed();
        }

        /// <summary>Buttons past the 12th on fromPage -> end of toPage, as many as fit.</summary>
        public void MoveHiddenButtons(int fromPage, int toPage)
        {
            var srcPage = Page(fromPage);
            var dstPage = Page(toPage);
            if (srcPage == null || dstPage == null || toPage == fromPage) return;
            var src = srcPage.Buttons;
            var dst = dstPage.Buttons;
            int moved = 0;
            while (src.Count > DeckPreviewPanel.MaxButtons && dst.Count < DeckPreviewPanel.MaxButtons)
            {
                dst.Add(src[DeckPreviewPanel.MaxButtons]);
                src.RemoveAt(DeckPreviewPanel.MaxButtons);
                moved++;
            }
            if (src.Count > DeckPreviewPanel.MaxButtons)
                MessageBox.Show(_owner, $"Moved {moved}; \"{dstPage.Name}\" is now full. " +
                                $"{src.Count - DeckPreviewPanel.MaxButtons} still hidden -- move them to another page.",
                                "ESDeck PC", MessageBoxButtons.OK, MessageBoxIcon.Information);
            ShowCurrent();
            Changed();
        }
    }
}
