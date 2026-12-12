using System;
using System.Drawing;
using System.Text;
using System.Windows.Forms;
using KerkenezMail.Languages;
using KerkenezMail.Services;

namespace KerkenezMail.UI.Tabs
{
    public class LogsView : UserControl
    {
        private readonly MailDatabaseService? _mailDb;

        private RichTextBox _rtbLog = null!;
        private ListView _lvAgentActivity = null!;
        private Label _lblTitle = null!;
        private Button _btnTabLive = null!;
        private Button _btnTabAgent = null!;
        private Button _btnRefresh = null!;
        private Button _btnCopy = null!;
        private Button _btnClear = null!;
        private readonly StringBuilder _logBuffer = new StringBuilder();
        private bool _showingAgentTab = false;

        public LogsView(MailDatabaseService? mailDb = null)
        {
            _mailDb = mailDb;
            InitializeComponent();
            LanguageManager.Instance.LanguageChanged += (s, e) => ApplyLocalization();
            SwitchSubTab(false);
        }

        private void InitializeComponent()
        {
            this.Dock = DockStyle.Fill;
            this.Font = new Font("Segoe UI", 9F, FontStyle.Regular);
            this.BackColor = Color.FromArgb(248, 249, 250);

            float scale = this.DeviceDpi / 96f;

            // Top Toolbar with balanced layout
            var topPanel = new Panel
            {
                Dock = DockStyle.Top,
                Height = (int)(58 * scale),
                Padding = new Padding((int)(16 * scale), (int)(12 * scale), (int)(16 * scale), (int)(12 * scale)),
                BackColor = Color.White
            };

            topPanel.Paint += (s, e) =>
            {
                using var p = new Pen(Color.FromArgb(222, 226, 230), 1);
                e.Graphics.DrawLine(p, 0, topPanel.Height - 1, topPanel.Width, topPanel.Height - 1);
            };

            var leftFlow = new FlowLayoutPanel
            {
                Dock = DockStyle.Left,
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = false,
                AutoSize = true
            };

            _lblTitle = new Label
            {
                Text = Lang.T(StringKeys.LogsTitle),
                AutoSize = true,
                Font = new Font("Segoe UI", 10.5F, FontStyle.Bold),
                ForeColor = Color.FromArgb(30, 30, 30),
                TextAlign = ContentAlignment.MiddleLeft,
                Padding = new Padding(0, (int)(5 * scale), (int)(14 * scale), 0)
            };

            _btnTabLive = new Button
            {
                Text = "📜 " + Lang.T(StringKeys.LogsTabLive),
                UseMnemonic = false,
                AutoSize = true,
                Padding = new Padding((int)(10 * scale), (int)(4 * scale), (int)(10 * scale), (int)(4 * scale)),
                Margin = new Padding(0, 0, (int)(6 * scale), 0),
                FlatStyle = FlatStyle.Flat,
                Cursor = Cursors.Hand
            };
            _btnTabLive.Click += (s, e) => SwitchSubTab(false);

            _btnTabAgent = new Button
            {
                Text = "🤖 " + Lang.T(StringKeys.LogsTabAgentActivity),
                UseMnemonic = false,
                AutoSize = true,
                Padding = new Padding((int)(10 * scale), (int)(4 * scale), (int)(10 * scale), (int)(4 * scale)),
                Margin = new Padding(0),
                FlatStyle = FlatStyle.Flat,
                Cursor = Cursors.Hand
            };
            _btnTabAgent.Click += (s, e) =>
            {
                SwitchSubTab(true);
                RefreshAgentActivity();
            };

            leftFlow.Controls.Add(_lblTitle);
            leftFlow.Controls.Add(_btnTabLive);
            leftFlow.Controls.Add(_btnTabAgent);

            var rightActions = new FlowLayoutPanel
            {
                Dock = DockStyle.Right,
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = false,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Margin = new Padding(0)
            };

            _btnRefresh = new Button
            {
                Text = "🔄 " + Lang.T(StringKeys.LogsBtnRefreshActivity),
                UseMnemonic = false,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Padding = new Padding((int)(12 * scale), (int)(5 * scale), (int)(12 * scale), (int)(5 * scale)),
                Margin = new Padding(0, 0, (int)(8 * scale), 0),
                FlatStyle = FlatStyle.System,
                Cursor = Cursors.Hand,
                Visible = false
            };
            _btnRefresh.Click += (s, e) => RefreshAgentActivity();

            _btnCopy = new Button
            {
                Text = "📋 " + Lang.T(StringKeys.LogsBtnCopy),
                UseMnemonic = false,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Padding = new Padding((int)(12 * scale), (int)(5 * scale), (int)(12 * scale), (int)(5 * scale)),
                Margin = new Padding(0, 0, (int)(8 * scale), 0),
                FlatStyle = FlatStyle.System,
                Cursor = Cursors.Hand
            };
            _btnCopy.Click += OnCopyClick;

            _btnClear = new Button
            {
                Text = "🧹 " + Lang.T(StringKeys.LogsBtnClear),
                UseMnemonic = false,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Padding = new Padding((int)(12 * scale), (int)(5 * scale), (int)(12 * scale), (int)(5 * scale)),
                Margin = new Padding(0),
                FlatStyle = FlatStyle.System,
                Cursor = Cursors.Hand
            };
            _btnClear.Click += OnClearClick;

            rightActions.Controls.Add(_btnRefresh);
            rightActions.Controls.Add(_btnCopy);
            rightActions.Controls.Add(_btnClear);

            topPanel.Controls.Add(leftFlow);
            topPanel.Controls.Add(rightActions);

            // RichTextBox Log Console
            _rtbLog = new RichTextBox
            {
                Dock = DockStyle.Fill,
                ReadOnly = true,
                BackColor = Color.FromArgb(30, 30, 30),
                ForeColor = Color.FromArgb(220, 220, 220),
                Font = new Font("Consolas", 9.5F, FontStyle.Regular),
                BorderStyle = BorderStyle.None,
                Margin = new Padding((int)(12 * scale)),
                ScrollBars = RichTextBoxScrollBars.Vertical
            };

            // Agent Activity ListView
            _lvAgentActivity = new ListView
            {
                Dock = DockStyle.Fill,
                View = View.Details,
                FullRowSelect = true,
                GridLines = true,
                BorderStyle = BorderStyle.FixedSingle,
                BackColor = Color.White,
                Font = new Font("Segoe UI", 9F),
                Visible = false
            };
            _lvAgentActivity.Columns.Add("Time", (int)(135 * scale));
            _lvAgentActivity.Columns.Add("Source", (int)(65 * scale));
            _lvAgentActivity.Columns.Add("Outcome", (int)(80 * scale));
            _lvAgentActivity.Columns.Add("Action", (int)(135 * scale));
            _lvAgentActivity.Columns.Add("Account", (int)(175 * scale));
            _lvAgentActivity.Columns.Add("Summary", (int)(360 * scale));

            var container = new Panel
            {
                Dock = DockStyle.Fill,
                Padding = new Padding((int)(14 * scale))
            };
            container.Controls.Add(_rtbLog);
            container.Controls.Add(_lvAgentActivity);

            this.Controls.Add(container);
            this.Controls.Add(topPanel);
        }

        private void SwitchSubTab(bool showAgent)
        {
            _showingAgentTab = showAgent;
            _rtbLog.Visible = !showAgent;
            _lvAgentActivity.Visible = showAgent;
            _btnRefresh.Visible = showAgent;

            _btnTabLive.BackColor = !showAgent ? Color.FromArgb(228, 240, 255) : Color.FromArgb(245, 247, 250);
            _btnTabLive.ForeColor = !showAgent ? Color.FromArgb(0, 90, 180) : Color.FromArgb(60, 65, 75);
            _btnTabLive.Font = new Font("Segoe UI", 9F, !showAgent ? FontStyle.Bold : FontStyle.Regular);

            _btnTabAgent.BackColor = showAgent ? Color.FromArgb(228, 240, 255) : Color.FromArgb(245, 247, 250);
            _btnTabAgent.ForeColor = showAgent ? Color.FromArgb(0, 90, 180) : Color.FromArgb(60, 65, 75);
            _btnTabAgent.Font = new Font("Segoe UI", 9F, showAgent ? FontStyle.Bold : FontStyle.Regular);
        }

        public void RefreshAgentActivity()
        {
            if (this.IsDisposed || _mailDb == null) return;
            if (this.InvokeRequired)
            {
                this.BeginInvoke(new Action(RefreshAgentActivity));
                return;
            }

            try
            {
                var entries = _mailDb.GetRecentAgentActivity(200);
                _lvAgentActivity.BeginUpdate();
                _lvAgentActivity.Items.Clear();

                if (entries.Count == 0)
                {
                    var emptyItem = new ListViewItem("-");
                    emptyItem.SubItems.Add("-");
                    emptyItem.SubItems.Add("-");
                    emptyItem.SubItems.Add("-");
                    emptyItem.SubItems.Add("-");
                    emptyItem.SubItems.Add(Lang.T(StringKeys.LogsAgentEmpty));
                    emptyItem.ForeColor = Color.Gray;
                    _lvAgentActivity.Items.Add(emptyItem);
                }
                else
                {
                    foreach (var entry in entries)
                    {
                        var lvi = new ListViewItem(entry.TimestampUtc.LocalDateTime.ToString("yyyy-MM-dd HH:mm:ss"));
                        lvi.SubItems.Add(entry.Source);
                        lvi.SubItems.Add(entry.Outcome);
                        lvi.SubItems.Add(entry.Action);
                        lvi.SubItems.Add(entry.AccountEmail ?? "-");
                        lvi.SubItems.Add(entry.Summary);

                        if (string.Equals(entry.Outcome, "allowed", StringComparison.OrdinalIgnoreCase))
                        {
                            lvi.ForeColor = Color.FromArgb(20, 110, 45);
                        }
                        else if (string.Equals(entry.Outcome, "denied", StringComparison.OrdinalIgnoreCase))
                        {
                            lvi.ForeColor = Color.FromArgb(180, 95, 0);
                            lvi.BackColor = Color.FromArgb(255, 248, 235);
                        }
                        else
                        {
                            lvi.ForeColor = Color.FromArgb(180, 30, 30);
                            lvi.BackColor = Color.FromArgb(255, 242, 242);
                        }

                        _lvAgentActivity.Items.Add(lvi);
                    }
                }

                _lvAgentActivity.EndUpdate();
            }
            catch { }
        }

        public void AppendLog(string message)
        {
            if (this.InvokeRequired)
            {
                this.BeginInvoke(new Action<string>(AppendLog), message);
                return;
            }

            string timestamp = DateTime.Now.ToString("HH:mm:ss");
            string line = message.StartsWith("\r\n")
                ? $"\r\n[{timestamp}] {message.TrimStart('\r', '\n')}"
                : $"[{timestamp}] {message}";

            _logBuffer.AppendLine(line);

            Color color = Color.FromArgb(220, 220, 220);
            if (message.Contains("[✓]")) color = Color.FromArgb(100, 220, 100);
            else if (message.Contains("[!]")) color = Color.FromArgb(255, 120, 120);
            else if (message.Contains("[*]")) color = Color.FromArgb(100, 180, 255);
            else if (message.Contains("Summary:")) color = Color.FromArgb(240, 210, 100);

            _rtbLog.SelectionStart = _rtbLog.TextLength;
            _rtbLog.SelectionLength = 0;
            _rtbLog.SelectionColor = color;
            _rtbLog.AppendText(line + "\r\n");
            _rtbLog.ScrollToCaret();
        }

        private void OnCopyClick(object? sender, EventArgs e)
        {
            if (_showingAgentTab)
            {
                if (_lvAgentActivity.Items.Count == 0) return;
                var sb = new StringBuilder();
                foreach (ListViewItem item in _lvAgentActivity.Items)
                {
                    sb.AppendLine($"{item.Text}\t{item.SubItems[1].Text}\t{item.SubItems[2].Text}\t{item.SubItems[3].Text}\t{item.SubItems[4].Text}\t{item.SubItems[5].Text}");
                }
                Clipboard.SetText(sb.ToString());
                MessageBox.Show(Lang.T(StringKeys.LogsCopiedMsg), Lang.T(StringKeys.CommonSuccess), MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            if (_rtbLog.TextLength > 0)
            {
                Clipboard.SetText(_rtbLog.Text);
                MessageBox.Show(Lang.T(StringKeys.LogsCopiedMsg), Lang.T(StringKeys.CommonSuccess), MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
        }

        private void OnClearClick(object? sender, EventArgs e)
        {
            if (_showingAgentTab)
            {
                _mailDb?.ClearAgentActivity();
                RefreshAgentActivity();
                return;
            }

            _logBuffer.Clear();
            _rtbLog.Clear();
        }

        public void ApplyLocalization()
        {
            if (this.IsDisposed) return;
            if (_lblTitle != null) _lblTitle.Text = Lang.T(StringKeys.LogsTitle);
            if (_btnTabLive != null) _btnTabLive.Text = "📜 " + Lang.T(StringKeys.LogsTabLive);
            if (_btnTabAgent != null) _btnTabAgent.Text = "🤖 " + Lang.T(StringKeys.LogsTabAgentActivity);
            if (_btnRefresh != null) _btnRefresh.Text = "🔄 " + Lang.T(StringKeys.LogsBtnRefreshActivity);
            if (_btnCopy != null) _btnCopy.Text = "📋 " + Lang.T(StringKeys.LogsBtnCopy);
            if (_btnClear != null) _btnClear.Text = "🧹 " + (_showingAgentTab ? Lang.T(StringKeys.LogsBtnClearActivity) : Lang.T(StringKeys.LogsBtnClear));
        }
    }
}
