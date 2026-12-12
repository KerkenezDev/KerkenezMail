using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;
using KerkenezMail.Languages;
using KerkenezMail.Models;
using KerkenezMail.Services;

namespace KerkenezMail.UI.Tabs
{
    public class DraftsView : UserControl
    {
        public event EventHandler<MailDraft>? OpenDraftRequested;
        public event EventHandler? NewDraftRequested;

        private readonly ConfigService _configService;
        private readonly DraftService _draftService;
        private readonly AgentSettingsService _agentSettingsService;
        private readonly IProgress<string> _logger;

        private Label _lblTitle = null!;
        private ComboBox _cboAccountFilter = null!;
        private ComboBox _cboOriginFilter = null!;
        private Button _btnSyncServer = null!;
        private Button _btnNewDraft = null!;
        private Button _btnOpenDraft = null!;
        private Button _btnDeleteDraft = null!;
        private ListView _lvDrafts = null!;
        private Label _lblPreviewMeta = null!;
        private Label _lblPreviewSubject = null!;
        private TextBox _txtPreviewBody = null!;
        private Button _btnPreviewOpen = null!;

        private List<MailDraft> _allDrafts = new List<MailDraft>();
        private List<MailDraft> _visibleDrafts = new List<MailDraft>();
        private bool _isSyncingServer;
        private bool _suppressFilters;

        public DraftsView(
            ConfigService configService,
            DraftService draftService,
            AgentSettingsService agentSettingsService,
            IProgress<string> logger)
        {
            _configService = configService;
            _draftService = draftService;
            _agentSettingsService = agentSettingsService;
            _logger = logger;

            InitializeComponent();
            LanguageManager.Instance.LanguageChanged += (s, e) => ApplyLocalization();
            ApplyLocalization();
            ReloadLocalDrafts();
        }

        private void InitializeComponent()
        {
            this.Dock = DockStyle.Fill;
            this.BackColor = Color.FromArgb(248, 249, 250);
            this.Font = new Font("Segoe UI", 9F, FontStyle.Regular);

            float scale = this.DeviceDpi / 96f;

            var topBar = new Panel
            {
                Dock = DockStyle.Top,
                Height = (int)(56 * scale),
                BackColor = Color.White,
                Padding = new Padding((int)(14 * scale), (int)(10 * scale), (int)(14 * scale), (int)(10 * scale))
            };
            topBar.Paint += (s, e) =>
            {
                using var p = new Pen(Color.FromArgb(222, 226, 230), 1);
                e.Graphics.DrawLine(p, 0, topBar.Height - 1, topBar.Width, topBar.Height - 1);
            };

            _lblTitle = new Label
            {
                Text = "📝 " + Lang.T(StringKeys.DraftsTitle),
                Dock = DockStyle.Left,
                AutoSize = true,
                Font = new Font("Segoe UI", 10.5F, FontStyle.Bold),
                ForeColor = Color.FromArgb(25, 30, 38),
                Padding = new Padding(0, (int)(5 * scale), (int)(12 * scale), 0)
            };

            var leftFilters = new FlowLayoutPanel
            {
                Dock = DockStyle.Left,
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = false,
                AutoSize = true,
                Padding = new Padding((int)(6 * scale), (int)(2 * scale), 0, 0)
            };

            _cboAccountFilter = new ComboBox
            {
                DropDownStyle = ComboBoxStyle.DropDownList,
                Width = (int)(170 * scale),
                Margin = new Padding(0, 0, (int)(8 * scale), 0)
            };
            _cboAccountFilter.SelectedIndexChanged += (s, e) => { if (!_suppressFilters) ApplyFilters(); };

            _cboOriginFilter = new ComboBox
            {
                DropDownStyle = ComboBoxStyle.DropDownList,
                Width = (int)(110 * scale),
                Margin = new Padding(0, 0, (int)(8 * scale), 0)
            };
            _cboOriginFilter.SelectedIndexChanged += (s, e) => { if (!_suppressFilters) ApplyFilters(); };

            leftFilters.Controls.Add(_cboAccountFilter);
            leftFilters.Controls.Add(_cboOriginFilter);

            var rightActions = new FlowLayoutPanel
            {
                Dock = DockStyle.Right,
                FlowDirection = FlowDirection.RightToLeft,
                WrapContents = false,
                AutoSize = true
            };

            _btnDeleteDraft = new Button
            {
                Text = "🗑 " + Lang.T(StringKeys.DraftsDeleteBtn),
                UseMnemonic = false,
                AutoSize = true,
                Padding = new Padding((int)(10 * scale), (int)(4 * scale), (int)(10 * scale), (int)(4 * scale)),
                Margin = new Padding((int)(6 * scale), 0, 0, 0),
                FlatStyle = FlatStyle.System,
                Cursor = Cursors.Hand
            };
            _btnDeleteDraft.Click += async (s, e) => await DeleteSelectedDraftAsync();

            _btnOpenDraft = new Button
            {
                Text = "✏️ " + Lang.T(StringKeys.DraftsOpenBtn),
                UseMnemonic = false,
                AutoSize = true,
                Padding = new Padding((int)(10 * scale), (int)(4 * scale), (int)(10 * scale), (int)(4 * scale)),
                Margin = new Padding((int)(6 * scale), 0, 0, 0),
                FlatStyle = FlatStyle.System,
                Font = new Font("Segoe UI", 9F, FontStyle.Bold),
                Cursor = Cursors.Hand
            };
            _btnOpenDraft.Click += (s, e) => OpenSelectedDraft();

            _btnNewDraft = new Button
            {
                Text = "➕ " + Lang.T(StringKeys.DraftsNewBtn),
                UseMnemonic = false,
                AutoSize = true,
                Padding = new Padding((int)(10 * scale), (int)(4 * scale), (int)(10 * scale), (int)(4 * scale)),
                Margin = new Padding((int)(6 * scale), 0, 0, 0),
                FlatStyle = FlatStyle.System,
                Cursor = Cursors.Hand
            };
            _btnNewDraft.Click += (s, e) => NewDraftRequested?.Invoke(this, EventArgs.Empty);

            _btnSyncServer = new Button
            {
                Text = "☁️ " + Lang.T(StringKeys.DraftsSyncServerBtn),
                UseMnemonic = false,
                AutoSize = true,
                Padding = new Padding((int)(10 * scale), (int)(4 * scale), (int)(10 * scale), (int)(4 * scale)),
                Margin = new Padding(0),
                FlatStyle = FlatStyle.System,
                Cursor = Cursors.Hand
            };
            _btnSyncServer.Click += async (s, e) => await SyncServerDraftsAsync();

            rightActions.Controls.Add(_btnDeleteDraft);
            rightActions.Controls.Add(_btnOpenDraft);
            rightActions.Controls.Add(_btnNewDraft);
            rightActions.Controls.Add(_btnSyncServer);

            topBar.Controls.Add(leftFilters);
            topBar.Controls.Add(_lblTitle);
            topBar.Controls.Add(rightActions);

            var split = new SplitContainer
            {
                Dock = DockStyle.Fill,
                Orientation = Orientation.Vertical,
                SplitterWidth = 6,
                BackColor = Color.FromArgb(228, 232, 238)
            };
            split.SplitterDistance = (int)(520 * scale);

            _lvDrafts = new ListView
            {
                Dock = DockStyle.Fill,
                View = View.Details,
                FullRowSelect = true,
                MultiSelect = false,
                GridLines = true,
                BorderStyle = BorderStyle.None,
                BackColor = Color.White,
                Font = new Font("Segoe UI", 9F)
            };
            _lvDrafts.Columns.Add("Origin", (int)(92 * scale));
            _lvDrafts.Columns.Add("Account", (int)(145 * scale));
            _lvDrafts.Columns.Add("To", (int)(140 * scale));
            _lvDrafts.Columns.Add("Subject", (int)(175 * scale));
            _lvDrafts.Columns.Add("Updated", (int)(110 * scale));
            _lvDrafts.Columns.Add("Sync", (int)(70 * scale));
            _lvDrafts.SelectedIndexChanged += (s, e) => UpdatePreview();
            _lvDrafts.DoubleClick += (s, e) => OpenSelectedDraft();

            var previewPanel = new Panel
            {
                Dock = DockStyle.Fill,
                BackColor = Color.White,
                Padding = new Padding((int)(16 * scale))
            };

            var previewHeader = new Panel
            {
                Dock = DockStyle.Top,
                Height = (int)(104 * scale),
                BackColor = Color.FromArgb(248, 250, 252),
                Padding = new Padding((int)(12 * scale), (int)(8 * scale), (int)(12 * scale), (int)(8 * scale))
            };
            previewHeader.Paint += (s, e) =>
            {
                using var p = new Pen(Color.FromArgb(220, 226, 234), 1);
                e.Graphics.DrawRectangle(p, 0, 0, previewHeader.Width - 1, previewHeader.Height - 1);
            };

            _btnPreviewOpen = new Button
            {
                Text = "✏️ " + Lang.T(StringKeys.DraftsOpenBtn),
                UseMnemonic = false,
                Dock = DockStyle.Right,
                Width = (int)(160 * scale),
                FlatStyle = FlatStyle.System,
                Font = new Font("Segoe UI", 9F, FontStyle.Bold),
                Cursor = Cursors.Hand,
                Enabled = false
            };
            _btnPreviewOpen.Click += (s, e) => OpenSelectedDraft();

            var headerTextPanel = new Panel { Dock = DockStyle.Fill };
            _lblPreviewSubject = new Label
            {
                Text = Lang.T(StringKeys.DraftsEmptyHint),
                Dock = DockStyle.Top,
                Height = (int)(26 * scale),
                Font = new Font("Segoe UI", 10.5F, FontStyle.Bold),
                ForeColor = Color.FromArgb(25, 35, 50),
                AutoEllipsis = true
            };
            _lblPreviewMeta = new Label
            {
                Text = "",
                Dock = DockStyle.Fill,
                Font = new Font("Segoe UI", 8.5F),
                ForeColor = Color.FromArgb(85, 95, 110)
            };
            headerTextPanel.Controls.Add(_lblPreviewMeta);
            headerTextPanel.Controls.Add(_lblPreviewSubject);

            previewHeader.Controls.Add(headerTextPanel);
            previewHeader.Controls.Add(_btnPreviewOpen);

            _txtPreviewBody = new TextBox
            {
                Dock = DockStyle.Fill,
                Multiline = true,
                ReadOnly = true,
                ScrollBars = ScrollBars.Vertical,
                BorderStyle = BorderStyle.FixedSingle,
                BackColor = Color.White,
                Font = new Font("Segoe UI", 9.5F),
                Margin = new Padding(0, (int)(10 * scale), 0, 0)
            };

            var bodySpacer = new Panel { Dock = DockStyle.Top, Height = (int)(10 * scale), BackColor = Color.White };
            previewPanel.Controls.Add(_txtPreviewBody);
            previewPanel.Controls.Add(bodySpacer);
            previewPanel.Controls.Add(previewHeader);

            split.Panel1.Controls.Add(_lvDrafts);
            split.Panel2.Controls.Add(previewPanel);

            this.Controls.Add(split);
            this.Controls.Add(topBar);
        }

        public void ReloadLocalDrafts()
        {
            if (this.IsDisposed) return;
            if (this.InvokeRequired)
            {
                this.BeginInvoke(new Action(ReloadLocalDrafts));
                return;
            }

            PopulateFilterDropdowns();
            var accounts = _configService.GetAccounts();
            _allDrafts = _draftService.ListDraftsAsync(accounts, includeServerDrafts: false).GetAwaiter().GetResult();
            ApplyFilters();
        }

        public async Task SyncServerDraftsAsync()
        {
            if (_isSyncingServer) return;
            _isSyncingServer = true;
            _btnSyncServer.Enabled = false;
            try
            {
                var accounts = _configService.GetAccounts();
                _logger.Report("[*] Syncing server Drafts folders...");
                _allDrafts = await _draftService.ListDraftsAsync(accounts, includeServerDrafts: true, logger: _logger);
                ApplyFilters();
                _logger.Report($"[✓] Loaded {_allDrafts.Count} draft(s) (local + server).");
            }
            catch (Exception ex)
            {
                _logger.Report($"[!] Server drafts sync error: {ex.Message}");
            }
            finally
            {
                _isSyncingServer = false;
                if (!_btnSyncServer.IsDisposed) _btnSyncServer.Enabled = true;
            }
        }

        private void PopulateFilterDropdowns()
        {
            _suppressFilters = true;
            try
            {
                string? prevAccId = (_cboAccountFilter.SelectedItem as AccountFilterItem)?.AccountId;
                int prevOriginIdx = _cboOriginFilter.SelectedIndex;

                _cboAccountFilter.Items.Clear();
                _cboAccountFilter.Items.Add(new AccountFilterItem(null, Lang.T(StringKeys.InboxAllAccounts)));
                foreach (var acc in _configService.GetAccounts())
                {
                    _cboAccountFilter.Items.Add(new AccountFilterItem(acc.Id, $"{acc.Name} ({acc.Email})"));
                }

                int accIdx = 0;
                for (int i = 0; i < _cboAccountFilter.Items.Count; i++)
                {
                    if (_cboAccountFilter.Items[i] is AccountFilterItem item &&
                        string.Equals(item.AccountId, prevAccId, StringComparison.OrdinalIgnoreCase))
                    {
                        accIdx = i;
                        break;
                    }
                }
                _cboAccountFilter.SelectedIndex = accIdx;

                _cboOriginFilter.Items.Clear();
                _cboOriginFilter.Items.Add(Lang.T(StringKeys.DraftsFilterAll));
                _cboOriginFilter.Items.Add(Lang.T(StringKeys.DraftsFilterAgent));
                _cboOriginFilter.Items.Add(Lang.T(StringKeys.DraftsFilterLocal));
                _cboOriginFilter.Items.Add(Lang.T(StringKeys.DraftsFilterServer));
                _cboOriginFilter.SelectedIndex = prevOriginIdx >= 0 && prevOriginIdx < 4 ? prevOriginIdx : 0;
            }
            finally
            {
                _suppressFilters = false;
            }
        }

        private void ApplyFilters()
        {
            string? selectedAccId = (_cboAccountFilter.SelectedItem as AccountFilterItem)?.AccountId;
            int originIdx = _cboOriginFilter.SelectedIndex;

            IEnumerable<MailDraft> q = _allDrafts;
            if (!string.IsNullOrWhiteSpace(selectedAccId))
            {
                q = q.Where(d => string.Equals(d.AccountId, selectedAccId, StringComparison.OrdinalIgnoreCase));
            }
            if (originIdx == 1) q = q.Where(d => d.Origin == DraftOrigin.Agent);
            else if (originIdx == 2) q = q.Where(d => d.Origin == DraftOrigin.User);
            else if (originIdx == 3) q = q.Where(d => d.Origin == DraftOrigin.Server);

            _visibleDrafts = q.OrderByDescending(d => d.UpdatedUtc).ToList();

            _lvDrafts.BeginUpdate();
            _lvDrafts.Items.Clear();
            foreach (var d in _visibleDrafts)
            {
                string badge = d.Origin switch
                {
                    DraftOrigin.Agent => Lang.T(StringKeys.DraftsBadgeAgent),
                    DraftOrigin.Server => Lang.T(StringKeys.DraftsBadgeServer),
                    _ => Lang.T(StringKeys.DraftsBadgeLocal)
                };
                string syncText = d.IsSyncedToServer ? ("☁️ " + Lang.T(StringKeys.DraftsSyncedTag)) : "Local";
                var lvi = new ListViewItem(badge) { Tag = d };
                lvi.SubItems.Add(string.IsNullOrWhiteSpace(d.AccountEmail) ? d.AccountName : d.AccountEmail);
                lvi.SubItems.Add(string.IsNullOrWhiteSpace(d.To) ? "(no recipient)" : d.To);
                lvi.SubItems.Add(string.IsNullOrWhiteSpace(d.Subject) ? "(No Subject)" : d.Subject);
                lvi.SubItems.Add(d.UpdatedUtc.LocalDateTime.ToString("dd/MM HH:mm"));
                lvi.SubItems.Add(syncText);
                if (d.Origin == DraftOrigin.Agent)
                {
                    lvi.BackColor = Color.FromArgb(240, 247, 255);
                }
                _lvDrafts.Items.Add(lvi);
            }
            _lvDrafts.EndUpdate();

            if (_lvDrafts.Items.Count > 0)
            {
                _lvDrafts.Items[0].Selected = true;
            }
            else
            {
                UpdatePreview();
            }
        }

        private MailDraft? GetSelectedDraft()
        {
            if (_lvDrafts.SelectedItems.Count == 0) return null;
            return _lvDrafts.SelectedItems[0].Tag as MailDraft;
        }

        private void UpdatePreview()
        {
            var draft = GetSelectedDraft();
            if (draft == null)
            {
                _lblPreviewSubject.Text = Lang.T(StringKeys.DraftsEmptyHint);
                _lblPreviewMeta.Text = "";
                _txtPreviewBody.Text = "";
                _btnPreviewOpen.Enabled = false;
                _btnOpenDraft.Enabled = false;
                _btnDeleteDraft.Enabled = false;
                return;
            }

            _btnPreviewOpen.Enabled = true;
            _btnOpenDraft.Enabled = true;
            _btnDeleteDraft.Enabled = true;

            _lblPreviewSubject.Text = string.IsNullOrWhiteSpace(draft.Subject) ? "(No Subject)" : draft.Subject;
            var meta = new StringBuilder();
            meta.AppendLine($"From: {draft.AccountName} <{draft.AccountEmail}>   |   Origin: {draft.Origin} ({draft.CreatedBy})");
            meta.AppendLine($"To: {draft.To}" +
                (string.IsNullOrWhiteSpace(draft.Cc) ? "" : $"   |   Cc: {draft.Cc}") +
                (string.IsNullOrWhiteSpace(draft.Bcc) ? "" : $"   |   Bcc: {draft.Bcc}"));
            meta.Append($"Updated: {draft.UpdatedUtc.LocalDateTime:yyyy-MM-dd HH:mm:ss}");
            _lblPreviewMeta.Text = meta.ToString();
            _txtPreviewBody.Text = draft.BodyMarkdown ?? string.Empty;
        }

        private void OpenSelectedDraft()
        {
            var draft = GetSelectedDraft();
            if (draft != null)
            {
                OpenDraftRequested?.Invoke(this, draft);
            }
        }

        private async Task DeleteSelectedDraftAsync()
        {
            var draft = GetSelectedDraft();
            if (draft == null) return;

            var confirm = MessageBox.Show(this, Lang.T(StringKeys.DraftsDeleteConfirm), Lang.T(StringKeys.CommonDelete), MessageBoxButtons.YesNo, MessageBoxIcon.Question);
            if (confirm != DialogResult.Yes) return;

            var account = _configService.GetAccounts().FirstOrDefault(a => string.Equals(a.Id, draft.AccountId, StringComparison.OrdinalIgnoreCase));
            if (draft.Origin == DraftOrigin.Server && draft.ServerUid.HasValue && account != null)
            {
                await _draftService.DeleteServerOnlyDraftAsync(account, draft.ServerUid.Value, _logger);
                _allDrafts.Remove(draft);
                ApplyFilters();
            }
            else
            {
                await _draftService.DeleteDraftAsync(draft.Id, account, _logger);
                ReloadLocalDrafts();
            }
        }

        public void ApplyLocalization()
        {
            if (this.IsDisposed) return;
            if (_lblTitle != null) _lblTitle.Text = "📝 " + Lang.T(StringKeys.DraftsTitle);
            if (_btnSyncServer != null) _btnSyncServer.Text = "☁️ " + Lang.T(StringKeys.DraftsSyncServerBtn);
            if (_btnNewDraft != null) _btnNewDraft.Text = "➕ " + Lang.T(StringKeys.DraftsNewBtn);
            if (_btnOpenDraft != null) _btnOpenDraft.Text = "✏️ " + Lang.T(StringKeys.DraftsOpenBtn);
            if (_btnPreviewOpen != null) _btnPreviewOpen.Text = "✏️ " + Lang.T(StringKeys.DraftsOpenBtn);
            if (_btnDeleteDraft != null) _btnDeleteDraft.Text = "🗑 " + Lang.T(StringKeys.DraftsDeleteBtn);
            PopulateFilterDropdowns();
        }

        private sealed class AccountFilterItem
        {
            public string? AccountId { get; }
            private readonly string _label;
            public AccountFilterItem(string? accountId, string label) { AccountId = accountId; _label = label; }
            public override string ToString() => _label;
        }
    }
}
