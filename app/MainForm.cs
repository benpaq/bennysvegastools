using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Windows.Forms;

namespace BennysVegasTools
{
    internal sealed class MainForm : Form
    {
        private readonly Panel _banner = new Panel();
        private readonly Label _bannerText = new Label();
        private readonly Button _bannerUpdate = new Button();
        private readonly LinkLabel _bannerNotes = new LinkLabel();
        private readonly Panel _pluginBanner = new Panel();
        private readonly Label _pluginText = new Label();
        private readonly Button _pluginButton = new Button();
        private readonly ListView _tools = new ListView();
        private readonly Button _checkButton = new Button();
        private readonly Button _scriptFolderButton = new Button();
        private readonly Button _syncMicsButton = new Button();
        private readonly Label _hint = new Label();
        private readonly StatusStrip _status = new StatusStrip();
        private readonly ToolStripStatusLabel _statusText = new ToolStripStatusLabel();
        private readonly ToolStripProgressBar _progress = new ToolStripProgressBar();

        private ReleaseInfo _pending;
        private bool _busy;

        public MainForm()
        {
            Text = AppInfo.ProductName + "  (" + AppInfo.VersionText + ")";
            Font = new Font("Segoe UI", 9f);
            AutoScaleMode = AutoScaleMode.Dpi;
            StartPosition = FormStartPosition.CenterScreen;
            MinimumSize = new Size(560, 380);
            Size = new Size(720, 460);
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }

            BuildLayout();
            LoadTools();
            Shown += async (s, e) => await CheckForUpdates(userAsked: false);
        }

        private void BuildLayout()
        {
            // Update banner (hidden until an update is found).
            _banner.Dock = DockStyle.Top;
            _banner.Height = 44;
            _banner.Padding = new Padding(10, 8, 10, 8);
            _banner.BackColor = Color.FromArgb(255, 244, 206);
            _banner.Visible = false;

            _bannerUpdate.Text = "Update now";
            _bannerUpdate.AutoSize = true;
            _bannerUpdate.Dock = DockStyle.Right;
            _bannerUpdate.Click += async (s, e) => await InstallUpdate();

            _bannerNotes.Text = "What's new";
            _bannerNotes.AutoSize = true;
            _bannerNotes.Dock = DockStyle.Right;
            _bannerNotes.Padding = new Padding(0, 6, 10, 0);
            _bannerNotes.LinkClicked += (s, e) => ShowNotes();

            _bannerText.Dock = DockStyle.Fill;
            _bannerText.TextAlign = ContentAlignment.MiddleLeft;

            _banner.Controls.Add(_bannerText);
            _banner.Controls.Add(_bannerNotes);
            _banner.Controls.Add(_bannerUpdate);

            // Plug-in banner (shown when a tool's VST3 isn't in the system folder yet, or is outdated).
            _pluginBanner.Dock = DockStyle.Top;
            _pluginBanner.Height = 44;
            _pluginBanner.Padding = new Padding(10, 8, 10, 8);
            _pluginBanner.BackColor = Color.FromArgb(222, 236, 255);
            _pluginBanner.Visible = false;
            _pluginButton.Text = "Install plug-in";
            _pluginButton.AutoSize = true;
            _pluginButton.Dock = DockStyle.Right;
            _pluginButton.Click += (s, e) => InstallPlugins();
            _pluginText.Dock = DockStyle.Fill;
            _pluginText.TextAlign = ContentAlignment.MiddleLeft;
            _pluginBanner.Controls.Add(_pluginText);
            _pluginBanner.Controls.Add(_pluginButton);

            // Installed tools.
            _tools.View = View.Details;
            _tools.FullRowSelect = true;
            _tools.HeaderStyle = ColumnHeaderStyle.Nonclickable;
            _tools.Dock = DockStyle.Fill;
            _tools.Columns.Add("Tool", 180);
            _tools.Columns.Add("Version", 70);
            _tools.Columns.Add("What it does", 420);

            // Bottom row of buttons and a hint.
            var bottom = new FlowLayoutPanel
            {
                Dock = DockStyle.Bottom,
                AutoSize = true,
                Padding = new Padding(8),
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = true,
            };
            _checkButton.Text = "Check for updates";
            _checkButton.AutoSize = true;
            _checkButton.Click += async (s, e) => await CheckForUpdates(userAsked: true);

            _scriptFolderButton.Text = "Open Script Menu folder";
            _scriptFolderButton.AutoSize = true;
            _scriptFolderButton.Click += (s, e) => OpenFolder(AppInfo.ScriptMenuDir);

            _syncMicsButton.Text = "Sync lav mics (WAV, for Audition)...";
            _syncMicsButton.AutoSize = true;
            _syncMicsButton.Click += (s, e) => new SyncMicsForm().Show(this);

            _hint.AutoSize = true;
            _hint.Padding = new Padding(8, 7, 0, 0);
            _hint.ForeColor = SystemColors.GrayText;
            _hint.Text = "In VEGAS: Tools > Scripting. New scripts show up after restarting VEGAS.";

            bottom.Controls.Add(_checkButton);
            bottom.Controls.Add(_scriptFolderButton);
            bottom.Controls.Add(_syncMicsButton);
            bottom.Controls.Add(_hint);

            _progress.Visible = false;
            _progress.Width = 160;
            _statusText.Spring = true;
            _statusText.TextAlign = ContentAlignment.MiddleLeft;
            _status.Items.Add(_statusText);
            _status.Items.Add(_progress);

            var body = new Panel { Dock = DockStyle.Fill, Padding = new Padding(8, 8, 8, 0) };
            body.Controls.Add(_tools);

            Controls.Add(body);
            Controls.Add(bottom);
            Controls.Add(_pluginBanner);
            Controls.Add(_banner);
            Controls.Add(_status);
        }

        private void LoadTools()
        {
            _tools.Items.Clear();
            var tools = ToolCatalog.LoadInstalled();
            foreach (var t in tools)
            {
                var item = new ListViewItem(t.Name);
                item.SubItems.Add(t.Version);
                item.SubItems.Add(t.Description);
                item.ToolTipText = t.Scripts.Count > 0
                    ? "Scripts: " + string.Join(", ", t.Scripts)
                    : t.Description;
                _tools.Items.Add(item);
            }
            _tools.ShowItemToolTips = true;
            if (tools.Count == 0)
                _tools.Items.Add(new ListViewItem(new[] { "(no tools installed yet)", "", "" }));

            var stale = PluginInstaller.OutOfDate(tools);
            _pluginBanner.Visible = stale.Count > 0;
            if (stale.Count > 0)
                _pluginText.Text = string.Join(", ", stale.Select(Path.GetFileNameWithoutExtension)) +
                    " for Audition/Premiere needs installing or updating (asks for admin).";
        }

        private void InstallPlugins()
        {
            var stale = PluginInstaller.OutOfDate(ToolCatalog.LoadInstalled());
            _pluginButton.Enabled = false;
            var error = PluginInstaller.Install(stale);
            _pluginButton.Enabled = true;
            if (error != null)
                MessageBox.Show(this, error, AppInfo.ProductName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            else
                MessageBox.Show(this, "Plug-in installed to " + PluginInstaller.SystemVst3Dir +
                    ".\n\nRestart Audition or Premiere. If it doesn't show up, open Effects > Audio Plug-In Manager and click Scan for Plug-Ins.",
                    AppInfo.ProductName, MessageBoxButtons.OK, MessageBoxIcon.Information);
            LoadTools();
        }

        private async System.Threading.Tasks.Task CheckForUpdates(bool userAsked)
        {
            if (_busy) return;
            _busy = true;
            _checkButton.Enabled = false;
            _statusText.Text = "Checking for updates…";
            try
            {
                var r = await Updater.CheckAsync();
                switch (r.State)
                {
                    case UpdateState.NotConfigured:
                        _statusText.Text = "Updates aren't set up in this build.";
                        if (userAsked)
                            MessageBox.Show(this, "This copy was built without an update source, so it can't check GitHub.",
                                AppInfo.ProductName, MessageBoxButtons.OK, MessageBoxIcon.Information);
                        break;
                    case UpdateState.NoReleases:
                        _statusText.Text = "No releases published yet.";
                        if (userAsked)
                            MessageBox.Show(this, "There are no releases on GitHub yet.", AppInfo.ProductName,
                                MessageBoxButtons.OK, MessageBoxIcon.Information);
                        break;
                    case UpdateState.UpToDate:
                        _statusText.Text = "You're up to date (" + AppInfo.VersionText + ").";
                        if (userAsked)
                            MessageBox.Show(this, "You have the latest version (" + AppInfo.VersionText + ").",
                                AppInfo.ProductName, MessageBoxButtons.OK, MessageBoxIcon.Information);
                        break;
                    case UpdateState.UpdateAvailable:
                        _pending = r.Latest;
                        var newV = AppInfo.Display(r.Latest.Version);
                        _bannerText.Text = "Update available: " + newV + ". You have " + AppInfo.VersionText + ".";
                        _bannerNotes.Visible = !string.IsNullOrWhiteSpace(r.Latest.Notes) || !string.IsNullOrEmpty(r.Latest.PageUrl);
                        _banner.Visible = true;
                        _statusText.Text = "Update available: " + newV;
                        if (userAsked) await InstallUpdate(ask: true);
                        break;
                }
            }
            catch (Exception ex)
            {
                _statusText.Text = "Couldn't check for updates.";
                if (userAsked)
                    MessageBox.Show(this, "Couldn't reach GitHub to check for updates.\n\n" + ex.Message,
                        AppInfo.ProductName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            finally
            {
                _busy = false;
                _checkButton.Enabled = true;
            }
        }

        private async System.Threading.Tasks.Task InstallUpdate(bool ask = false)
        {
            if (_pending == null) return;
            if (ask)
            {
                var notes = (_pending.Notes ?? "").Trim();
                if (notes.Length > 800) notes = notes.Substring(0, 800) + "…";
                var msg = "An update (" + AppInfo.Display(_pending.Version) + ") is available.\n\n" +
                          (notes.Length > 0 ? notes + "\n\n" : "") +
                          "Install it now? The app will close and reopen when it's done.";
                if (MessageBox.Show(this, msg, AppInfo.ProductName, MessageBoxButtons.YesNo,
                        MessageBoxIcon.Question) != DialogResult.Yes)
                    return;
            }

            _busy = true;
            _checkButton.Enabled = false;
            _bannerUpdate.Enabled = false;
            _progress.Visible = true;
            _progress.Value = 0;
            _statusText.Text = "Downloading " + _pending.AssetName + "…";
            var launched = false;
            try
            {
                var progress = new Progress<double>(p => _progress.Value = Math.Max(0, Math.Min(100, (int)(p * 100))));
                var path = await Updater.DownloadAsync(_pending, progress);
                _statusText.Text = "Installing…";
                Updater.RunInstaller(path);
                launched = true;
            }
            catch (Exception ex)
            {
                _statusText.Text = "Update failed.";
                MessageBox.Show(this, "The update didn't finish.\n\n" + ex.Message, AppInfo.ProductName,
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            finally
            {
                _busy = false;
                _checkButton.Enabled = true;
                _bannerUpdate.Enabled = true;
                _progress.Visible = false;
            }
            if (launched) Close();
        }

        private void ShowNotes()
        {
            if (_pending == null) return;
            if (!string.IsNullOrEmpty(_pending.PageUrl))
                Process.Start(new ProcessStartInfo(_pending.PageUrl) { UseShellExecute = true });
            else
                MessageBox.Show(this, _pending.Notes, "What's new in " + AppInfo.Display(_pending.Version));
        }

        private void OpenFolder(string path)
        {
            try
            {
                Directory.CreateDirectory(path);
                Process.Start(new ProcessStartInfo("explorer.exe", "\"" + path + "\"") { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, ex.Message, AppInfo.ProductName);
            }
        }
    }
}
