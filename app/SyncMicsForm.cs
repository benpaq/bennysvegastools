using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace BennysVegasTools
{
    /// <summary>
    /// Sync Lav Mics for Audition (or any editor): drop the recorders' WAV files, and every mic
    /// after the first is written as "&lt;name&gt; (synced).wav", lined up with the first one from
    /// sample 0. The engine is the same code as the VEGAS script (tools/SyncMics/script),
    /// compiled in with SYNCMICS_APP.
    /// </summary>
    internal sealed class SyncMicsForm : Form
    {
        private readonly TextBox _ref = new TextBox();
        private readonly ListBox _others = new ListBox();
        private readonly NumericUpDown _search = new NumericUpDown();
        private readonly CheckBox _drift = new CheckBox();
        private readonly CheckBox _polarity = new CheckBox();
        private readonly CheckBox _perTalker = new CheckBox();
        private readonly CheckBox _duck = new CheckBox();
        private readonly NumericUpDown _duckDb = new NumericUpDown();
        private readonly Button _sync = new Button();
        private readonly Button _openFolder = new Button();
        private readonly ProgressBar _bar = new ProgressBar();
        private readonly Label _status = new Label();
        private readonly TextBox _report = new TextBox();
        private string _lastOutput;
        private bool _busy;

        public SyncMicsForm()
        {
            Text = "Sync Lav Mics";
            Font = new Font("Segoe UI", 9f);
            AutoScaleMode = AutoScaleMode.Dpi;
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(620, 600);
            MinimumSize = new Size(560, 520);
            AllowDrop = true;
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }

            var opt = EntryPoint.Options.Load();
            var table = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(12), ColumnCount = 3 };
            table.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            table.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            table.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

            var intro = new Label
            {
                Text = "Drop the lav recorders' WAV files here. The first one is the reference and is left alone; " +
                       "every other mic is saved as \"<name> (synced).wav\" next to it, lined up to the reference " +
                       "from the very first sample. With \"lower the mic that isn't talking\" on, the reference is also saved as " +
                       "\"<name> (ducked).wav\". In Audition, put the files at the same start time.",
                AutoSize = true, MaximumSize = new Size(590, 0), Margin = new Padding(0, 0, 0, 10)
            };
            table.Controls.Add(intro, 0, 0); table.SetColumnSpan(intro, 3);

            table.Controls.Add(new Label { Text = "Reference mic:", AutoSize = true, Margin = new Padding(0, 7, 6, 0) }, 0, 1);
            _ref.Dock = DockStyle.Fill; _ref.ReadOnly = true;
            table.Controls.Add(_ref, 1, 1);
            var browseRef = new Button { Text = "Browse...", AutoSize = true };
            browseRef.Click += (s, e) => { var f = PickWavs(false); if (f.Length > 0) _ref.Text = f[0]; };
            table.Controls.Add(browseRef, 2, 1);

            table.Controls.Add(new Label { Text = "Mics to sync:", AutoSize = true, Margin = new Padding(0, 7, 6, 0) }, 0, 2);
            _others.Dock = DockStyle.Fill; _others.Height = 90; _others.HorizontalScrollbar = true;
            table.Controls.Add(_others, 1, 2);
            var side = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false };
            var add = new Button { Text = "Add...", AutoSize = true };
            add.Click += (s, e) => { foreach (var f in PickWavs(true)) AddOther(f); };
            var remove = new Button { Text = "Remove", AutoSize = true };
            remove.Click += (s, e) => { if (_others.SelectedIndex >= 0) _others.Items.RemoveAt(_others.SelectedIndex); };
            side.Controls.Add(add); side.Controls.Add(remove);
            table.Controls.Add(side, 2, 2);

            var opts = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false, Margin = new Padding(0, 8, 0, 0) };
            var searchRow = new FlowLayoutPanel { AutoSize = true, WrapContents = false };
            searchRow.Controls.Add(new Label { Text = "Recorders started within (seconds of each other):", AutoSize = true, Margin = new Padding(0, 6, 6, 0) });
            _search.Minimum = 1; _search.Maximum = 600; _search.Value = 60; _search.Width = 70;
            searchRow.Controls.Add(_search);
            opts.Controls.Add(searchRow);
            _drift.Text = "Fix drift (recorders running at slightly different speeds)"; _drift.AutoSize = true; _drift.Checked = opt.FixDrift;
            _polarity.Text = "Fix polarity (flip a mic that's upside-down)"; _polarity.AutoSize = true; _polarity.Checked = opt.FixPolarity;
            _perTalker.Text = "Two people, one lav each: line up the bleed per talker"; _perTalker.AutoSize = true; _perTalker.Checked = opt.PerTalker;
            opts.Controls.Add(_drift); opts.Controls.Add(_polarity); opts.Controls.Add(_perTalker);
            var duckRow = new FlowLayoutPanel { AutoSize = true, WrapContents = false };
            _duck.Text = "Lower the mic that isn't being talked into by"; _duck.AutoSize = true; _duck.Checked = opt.Duck;
            _duckDb.Minimum = 1; _duckDb.Maximum = 40; _duckDb.Width = 50;
            _duckDb.Value = (decimal)Math.Max(1, Math.Min(40, opt.DuckDb));
            duckRow.Controls.Add(_duck); duckRow.Controls.Add(_duckDb);
            duckRow.Controls.Add(new Label { Text = "dB (both stay up when you talk at once)", AutoSize = true, Margin = new Padding(4, 6, 0, 0) });
            opts.Controls.Add(duckRow);
            table.Controls.Add(opts, 0, 3); table.SetColumnSpan(opts, 3);

            var actions = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0, 8, 0, 0) };
            _sync.Text = "Sync"; _sync.AutoSize = true; _sync.Click += async (s, e) => await RunSync();
            _openFolder.Text = "Open folder"; _openFolder.AutoSize = true; _openFolder.Enabled = false;
            _openFolder.Click += (s, e) =>
            {
                if (_lastOutput != null && File.Exists(_lastOutput))
                    Process.Start("explorer.exe", "/select,\"" + _lastOutput + "\"");
            };
            _bar.Width = 220; _bar.Maximum = 1000; _bar.Margin = new Padding(10, 6, 0, 0);
            actions.Controls.Add(_sync); actions.Controls.Add(_openFolder); actions.Controls.Add(_bar);
            table.Controls.Add(actions, 0, 4); table.SetColumnSpan(actions, 3);

            _status.AutoSize = true; _status.ForeColor = SystemColors.GrayText; _status.Margin = new Padding(0, 6, 0, 4);
            table.Controls.Add(_status, 0, 5); table.SetColumnSpan(_status, 3);

            _report.Multiline = true; _report.ReadOnly = true; _report.ScrollBars = ScrollBars.Vertical; _report.Dock = DockStyle.Fill;
            table.Controls.Add(_report, 0, 6); table.SetColumnSpan(_report, 3);
            table.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            table.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            table.RowStyles.Add(new RowStyle(SizeType.Absolute, 100));
            table.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            table.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            table.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            table.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            Controls.Add(table);

            DragEnter += (s, e) => { if (!_busy && e.Data.GetDataPresent(DataFormats.FileDrop)) e.Effect = DragDropEffects.Copy; };
            DragDrop += (s, e) =>
            {
                var files = (string[])e.Data.GetData(DataFormats.FileDrop);
                foreach (var f in files.Where(f => f.EndsWith(".wav", StringComparison.OrdinalIgnoreCase) && !IsOurOutput(f)).OrderBy(f => f))
                {
                    if (_ref.Text.Length == 0) _ref.Text = f;
                    else AddOther(f);
                }
            };
            FormClosing += (s, e) => { if (_busy) e.Cancel = true; };
        }

        private void AddOther(string f)
        {
            if (string.Equals(f, _ref.Text, StringComparison.OrdinalIgnoreCase) || _others.Items.Contains(f)) return;
            if (IsOurOutput(f)) return;
            _others.Items.Add(f);
        }

        private static bool IsOurOutput(string f)
        {
            var stem = Path.GetFileNameWithoutExtension(f);
            return stem.EndsWith("(synced)", StringComparison.OrdinalIgnoreCase) || stem.EndsWith("(ducked)", StringComparison.OrdinalIgnoreCase);
        }

        private string[] PickWavs(bool multi)
        {
            using (var d = new OpenFileDialog { Filter = "WAV files (*.wav)|*.wav", Multiselect = multi })
                return d.ShowDialog(this) == DialogResult.OK ? d.FileNames : new string[0];
        }

        private async Task RunSync()
        {
            if (_ref.Text.Length == 0 || _others.Items.Count == 0)
            {
                MessageBox.Show(this, "Add a reference mic and at least one mic to sync.", Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            var opt = EntryPoint.Options.Load();
            opt.FixDrift = _drift.Checked; opt.FixPolarity = _polarity.Checked; opt.PerTalker = _perTalker.Checked;
            opt.Duck = _duck.Checked; opt.DuckDb = (double)_duckDb.Value;
            opt.Save();
            opt.SearchSeconds = (double)_search.Value;

            string refPath = _ref.Text;
            var others = _others.Items.Cast<string>().ToList();
            string ffmpeg = EntryPoint.FindFfmpeg();
            var report = new StringBuilder();
            _busy = true; _sync.Enabled = false; _openFolder.Enabled = false; _report.Text = "";
            try
            {
                for (int i = 0; i < others.Count; i++)
                {
                    string other = others[i];
                    string name = Path.GetFileName(other);
                    string outPath = Path.Combine(Path.GetDirectoryName(other),
                        Path.GetFileNameWithoutExtension(other) + " (synced).wav");
                    int idx = i;
                    EntryPoint.ProgressFn measure = f => SetProgress(idx, others.Count, 0.6 * f, "Measuring " + name + "...");
                    EntryPoint.ProgressFn write = f => SetProgress(idx, others.Count, 0.6 + 0.4 * f, "Writing " + Path.GetFileName(outPath) + "...");
                    try
                    {
                        await Task.Run(() =>
                        {
                            var plan = EntryPoint.AnalyseFiles(refPath, other, opt, ffmpeg, measure);
                            EntryPoint.WriteSynced(other, outPath, plan, write);
                            string saved = Path.GetFileName(outPath);
                            if (plan.DuckA != null && others.Count == 1)
                            {
                                string refOut = Path.Combine(Path.GetDirectoryName(refPath),
                                    Path.GetFileNameWithoutExtension(refPath) + " (ducked).wav");
                                EntryPoint.WriteDuckedReference(refPath, refOut, plan,
                                    f => SetProgress(idx, others.Count, 1.0, "Writing " + Path.GetFileName(refOut) + "..."));
                                saved += " and " + Path.GetFileName(refOut);
                            }
                            lock (report) report.AppendLine(name + ": " + plan.Summary + Environment.NewLine + "  Saved " + saved + Environment.NewLine);
                        });
                        _lastOutput = outPath;
                    }
                    catch (Exception ex)
                    {
                        report.AppendLine(name + ": not synced. " + ex.Message + Environment.NewLine);
                    }
                    _report.Text = report.ToString().Replace("\r\n", "\n").Replace("\n", Environment.NewLine);
                }
                _status.Text = _lastOutput != null ? "Done. Put the reference and the synced file(s) at the same start time." : "Nothing was synced.";
            }
            finally
            {
                _busy = false; _sync.Enabled = true; _openFolder.Enabled = _lastOutput != null; _bar.Value = 0;
            }
        }

        private void SetProgress(int i, int n, double f, string text)
        {
            if (IsDisposed) return;
            BeginInvoke((Action)(() =>
            {
                _bar.Value = Math.Max(0, Math.Min(1000, (int)((i + f) / n * 1000)));
                _status.Text = text;
            }));
        }
    }
}
