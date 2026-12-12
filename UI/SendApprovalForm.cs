using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Windows.Forms;
using Microsoft.Win32;
using KerkenezMail.Languages;
using KerkenezMail.Models;
using KerkenezMail.Services;

namespace KerkenezMail.UI
{
    public enum ApprovalDecision
    {
        Pending = 0,
        Approve = 1,
        Reject = 2,
        EditInApp = 3,
        RejectAllAndPause = 4,
        TimedOut = 5,
        WorkstationLocked = 6
    }

    public sealed class SendApprovalForm : Form
    {
        private readonly AgentSendRequest _request;
        private readonly int _totalPendingCount;
        private readonly System.Windows.Forms.Timer _armingTimer;
        private readonly System.Windows.Forms.Timer _countdownTimer;

        private Button _btnApprove = null!;
        private Button _btnEditInApp = null!;
        private Button _btnReject = null!;
        private Button _btnRejectAllPause = null!;
        private Label _lblCountdown = null!;
        private CheckBox? _chkApproveExternalFiles;
        private bool _isArmed = false;

        public ApprovalDecision Decision { get; private set; } = ApprovalDecision.Pending;

        protected override bool ShowWithoutActivation => true;

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= NativeMethods.WS_EX_NOACTIVATE | NativeMethods.WS_EX_TOPMOST | NativeMethods.WS_EX_TOOLWINDOW;
                return cp;
            }
        }

        public SendApprovalForm(AgentSendRequest request, int totalPendingCount = 1)
        {
            _request = request ?? throw new ArgumentNullException(nameof(request));
            _totalPendingCount = Math.Max(1, totalPendingCount);

            InitializeComponent();
            PositionBottomRight();

            SystemEvents.SessionSwitch += OnSystemSessionSwitch;

            _armingTimer = new System.Windows.Forms.Timer { Interval = 700 };
            _armingTimer.Tick += (s, e) =>
            {
                _armingTimer.Stop();
                _isArmed = true;
                UpdateApproveButtonState();
            };
            _armingTimer.Start();

            _countdownTimer = new System.Windows.Forms.Timer { Interval = 1000 };
            _countdownTimer.Tick += OnCountdownTick;
            _countdownTimer.Start();
            UpdateCountdownLabel();
        }

        public void ShowNonActivating()
        {
            if (!this.IsHandleCreated)
            {
                this.CreateHandle();
            }
            NativeMethods.ShowWindow(this.Handle, NativeMethods.SW_SHOWNOACTIVATE);
        }

        private void InitializeComponent()
        {
            this.AutoScaleMode = AutoScaleMode.Dpi;
            this.FormBorderStyle = FormBorderStyle.FixedDialog;
            this.MaximizeBox = false;
            this.MinimizeBox = false;
            this.ControlBox = false;
            this.ShowInTaskbar = true;
            this.TopMost = true;
            this.StartPosition = FormStartPosition.Manual;
            this.Font = new Font("Segoe UI", 9F, FontStyle.Regular);
            this.BackColor = Color.FromArgb(248, 249, 251);
            this.Text = Lang.T(StringKeys.ApprovalPopupTitle);

            float scale = this.DeviceDpi / 96f;
            int width = (int)(520 * scale);
            int height = (int)((_request.Attachments.Count > 0 ? 540 : 455) * scale);
            this.Size = new Size(width, height);

            try
            {
                using var stream = typeof(SendApprovalForm).Assembly.GetManifestResourceStream("KerkenezMail.app.ico");
                if (stream != null) this.Icon = new Icon(stream);
            }
            catch { }

            // 1. Header Banner
            var headerPanel = new Panel
            {
                Dock = DockStyle.Top,
                Height = (int)(46 * scale),
                BackColor = Color.FromArgb(24, 52, 92),
                Padding = new Padding((int)(14 * scale), (int)(8 * scale), (int)(14 * scale), (int)(8 * scale))
            };

            var lblTitle = new Label
            {
                Text = "✉️  " + Lang.T(StringKeys.ApprovalPopupTitle),
                Dock = DockStyle.Left,
                AutoSize = true,
                Font = new Font("Segoe UI", 10F, FontStyle.Bold),
                ForeColor = Color.White,
                Padding = new Padding(0, (int)(4 * scale), 0, 0)
            };

            var headerRight = new FlowLayoutPanel
            {
                Dock = DockStyle.Right,
                FlowDirection = FlowDirection.RightToLeft,
                AutoSize = true,
                WrapContents = false,
                Padding = new Padding(0, (int)(5 * scale), 0, 0)
            };

            _lblCountdown = new Label
            {
                Text = "",
                AutoSize = true,
                Font = new Font("Segoe UI", 8.5F, FontStyle.Bold),
                ForeColor = Color.FromArgb(255, 224, 140),
                Margin = new Padding((int)(8 * scale), 0, 0, 0)
            };
            headerRight.Controls.Add(_lblCountdown);

            if (_totalPendingCount > 1)
            {
                var lblQueue = new Label
                {
                    Text = Lang.Format(StringKeys.ApprovalQueueBadge, 1, _totalPendingCount),
                    AutoSize = true,
                    Font = new Font("Segoe UI", 8F, FontStyle.Bold),
                    ForeColor = Color.White,
                    BackColor = Color.FromArgb(0, 120, 215),
                    Padding = new Padding(6, 2, 6, 2),
                    Margin = new Padding(0)
                };
                headerRight.Controls.Add(lblQueue);
            }

            headerPanel.Controls.Add(lblTitle);
            headerPanel.Controls.Add(headerRight);

            // 2. Metadata Card
            var metaPanel = new Panel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                BackColor = Color.White,
                Padding = new Padding((int)(14 * scale), (int)(10 * scale), (int)(14 * scale), (int)(10 * scale))
            };
            metaPanel.Paint += (s, e) =>
            {
                using var p = new Pen(Color.FromArgb(222, 226, 232), 1);
                e.Graphics.DrawLine(p, 0, metaPanel.Height - 1, metaPanel.Width, metaPanel.Height - 1);
            };

            var tblMeta = new TableLayoutPanel
            {
                Dock = DockStyle.Top,
                ColumnCount = 2,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink
            };
            tblMeta.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 72 * scale));
            tblMeta.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));

            AddMetaRow(tblMeta, "From:", $"{_request.AccountName} <{_request.AccountEmail}>  [{_request.Source.ToUpperInvariant()}]", false);
            AddMetaRow(tblMeta, "To:", _request.To, false);
            if (!string.IsNullOrWhiteSpace(_request.Cc))
            {
                AddMetaRow(tblMeta, "Cc:", _request.Cc, false);
            }
            if (!string.IsNullOrWhiteSpace(_request.Bcc))
            {
                AddMetaRow(tblMeta, "Bcc:", _request.Bcc + "  ⚠️ (BCC)", true);
            }
            AddMetaRow(tblMeta, "Subject:", string.IsNullOrWhiteSpace(_request.Subject) ? "(No Subject)" : _request.Subject, false, boldValue: true);

            metaPanel.Controls.Add(tblMeta);

            // 3. Footer Action Buttons
            var footerPanel = new Panel
            {
                Dock = DockStyle.Bottom,
                Height = (int)(52 * scale),
                BackColor = Color.FromArgb(240, 243, 247),
                Padding = new Padding((int)(12 * scale), (int)(8 * scale), (int)(12 * scale), (int)(8 * scale))
            };
            footerPanel.Paint += (s, e) =>
            {
                using var p = new Pen(Color.FromArgb(218, 222, 228), 1);
                e.Graphics.DrawLine(p, 0, 0, footerPanel.Width, 0);
            };

            var rightButtons = new FlowLayoutPanel
            {
                Dock = DockStyle.Right,
                FlowDirection = FlowDirection.RightToLeft,
                AutoSize = true,
                WrapContents = false
            };

            _btnApprove = new Button
            {
                Text = "✓ " + Lang.T(StringKeys.ApprovalBtnApprove),
                UseMnemonic = false,
                AutoSize = true,
                Padding = new Padding((int)(10 * scale), (int)(4 * scale), (int)(10 * scale), (int)(4 * scale)),
                Margin = new Padding((int)(6 * scale), 0, 0, 0),
                FlatStyle = FlatStyle.System,
                Font = new Font("Segoe UI", 9F, FontStyle.Bold),
                Enabled = false,
                Cursor = Cursors.Hand
            };
            _btnApprove.Click += (s, e) =>
            {
                if (!_isArmed) return;
                if (_request.RequiresExternalAttachmentApproval && _chkApproveExternalFiles != null && !_chkApproveExternalFiles.Checked) return;
                Decision = ApprovalDecision.Approve;
                this.Close();
            };

            _btnEditInApp = new Button
            {
                Text = "✏️ " + Lang.T(StringKeys.ApprovalBtnEditInApp),
                UseMnemonic = false,
                AutoSize = true,
                Padding = new Padding((int)(8 * scale), (int)(4 * scale), (int)(8 * scale), (int)(4 * scale)),
                Margin = new Padding((int)(6 * scale), 0, 0, 0),
                FlatStyle = FlatStyle.System,
                Cursor = Cursors.Hand
            };
            _btnEditInApp.Click += (s, e) =>
            {
                Decision = ApprovalDecision.EditInApp;
                this.Close();
            };

            _btnReject = new Button
            {
                Text = "✕ " + Lang.T(StringKeys.ApprovalBtnReject),
                UseMnemonic = false,
                AutoSize = true,
                Padding = new Padding((int)(8 * scale), (int)(4 * scale), (int)(8 * scale), (int)(4 * scale)),
                Margin = new Padding(0),
                FlatStyle = FlatStyle.System,
                Cursor = Cursors.Hand
            };
            _btnReject.Click += (s, e) =>
            {
                Decision = ApprovalDecision.Reject;
                this.Close();
            };

            rightButtons.Controls.Add(_btnApprove);
            rightButtons.Controls.Add(_btnEditInApp);
            rightButtons.Controls.Add(_btnReject);

            _btnRejectAllPause = new Button
            {
                Text = "⏸ " + Lang.T(StringKeys.ApprovalBtnRejectAllPause),
                UseMnemonic = false,
                Dock = DockStyle.Left,
                AutoSize = true,
                Padding = new Padding((int)(8 * scale), (int)(4 * scale), (int)(8 * scale), (int)(4 * scale)),
                FlatStyle = FlatStyle.System,
                ForeColor = Color.FromArgb(150, 35, 35),
                Cursor = Cursors.Hand
            };
            _btnRejectAllPause.Click += (s, e) =>
            {
                Decision = ApprovalDecision.RejectAllAndPause;
                this.Close();
            };

            footerPanel.Controls.Add(_btnRejectAllPause);
            footerPanel.Controls.Add(rightButtons);

            // 4. Attachments Panel (if any)
            Panel? attachmentsPanel = null;
            if (_request.Attachments != null && _request.Attachments.Count > 0)
            {
                attachmentsPanel = new Panel
                {
                    Dock = DockStyle.Bottom,
                    AutoSize = true,
                    AutoSizeMode = AutoSizeMode.GrowAndShrink,
                    BackColor = _request.RequiresExternalAttachmentApproval ? Color.FromArgb(255, 245, 235) : Color.FromArgb(245, 247, 250),
                    Padding = new Padding((int)(14 * scale), (int)(8 * scale), (int)(14 * scale), (int)(8 * scale))
                };
                attachmentsPanel.Paint += (s, e) =>
                {
                    using var p = new Pen(_request.RequiresExternalAttachmentApproval ? Color.FromArgb(220, 120, 40) : Color.FromArgb(220, 226, 232), 1);
                    e.Graphics.DrawLine(p, 0, 0, attachmentsPanel.Width, 0);
                };

                var attFlow = new FlowLayoutPanel
                {
                    Dock = DockStyle.Top,
                    FlowDirection = FlowDirection.TopDown,
                    WrapContents = false,
                    AutoSize = true
                };

                int extCount = _request.Attachments.Count(a => a.IsOutsideApprovedFolders);
                if (_request.RequiresExternalAttachmentApproval)
                {
                    attFlow.Controls.Add(new Label
                    {
                        Text = Lang.Format(StringKeys.ApprovalExternalAttWarning, extCount),
                        AutoSize = true,
                        Font = new Font("Segoe UI", 8.75F, FontStyle.Bold),
                        ForeColor = Color.FromArgb(170, 45, 10),
                        Margin = new Padding(0, 0, 0, 4)
                    });
                }

                foreach (var att in _request.Attachments)
                {
                    string sizeText = att.FileSizeBytes < 1024 ? $"{att.FileSizeBytes} B" :
                        (att.FileSizeBytes < 1024 * 1024 ? $"{att.FileSizeBytes / 1024.0:F1} KB" : $"{att.FileSizeBytes / (1024.0 * 1024.0):F1} MB");
                    string tag = att.IsOutsideApprovedFolders ? " [OUTSIDE APPROVED FOLDERS]" : " [Approved folder]";
                    attFlow.Controls.Add(new Label
                    {
                        Text = $"📎 {att.FileName} ({sizeText}){tag}\r\n    {att.FilePath}",
                        AutoSize = true,
                        MaximumSize = new Size(width - (int)(36 * scale), 0),
                        Font = new Font("Segoe UI", 8F),
                        ForeColor = att.IsOutsideApprovedFolders ? Color.FromArgb(140, 35, 15) : Color.FromArgb(55, 65, 80),
                        Margin = new Padding(0, 0, 0, 3)
                    });
                }

                if (_request.RequiresExternalAttachmentApproval)
                {
                    _chkApproveExternalFiles = new CheckBox
                    {
                        Text = Lang.Format(StringKeys.ApprovalExternalAttCheck, extCount),
                        AutoSize = true,
                        Font = new Font("Segoe UI", 8.5F, FontStyle.Bold),
                        ForeColor = Color.FromArgb(150, 30, 10),
                        Margin = new Padding(0, 4, 0, 0)
                    };
                    _chkApproveExternalFiles.CheckedChanged += (s, e) => UpdateApproveButtonState();
                    attFlow.Controls.Add(_chkApproveExternalFiles);
                }

                attachmentsPanel.Controls.Add(attFlow);
            }

            // 5. Scrollable Body Preview
            var bodyContainer = new Panel
            {
                Dock = DockStyle.Fill,
                Padding = new Padding((int)(14 * scale), (int)(8 * scale), (int)(14 * scale), (int)(10 * scale)),
                BackColor = Color.FromArgb(248, 249, 251)
            };

            var lblBodyHint = new Label
            {
                Text = Lang.T(StringKeys.ApprovalScrollHint),
                Dock = DockStyle.Top,
                Height = (int)(20 * scale),
                Font = new Font("Segoe UI", 8F),
                ForeColor = Color.FromArgb(100, 110, 125)
            };

            var txtBody = new TextBox
            {
                Dock = DockStyle.Fill,
                Multiline = true,
                ReadOnly = true,
                ScrollBars = ScrollBars.Vertical,
                BackColor = Color.White,
                BorderStyle = BorderStyle.FixedSingle,
                Font = new Font("Segoe UI", 9.25F),
                Text = _request.BodyMarkdown ?? string.Empty
            };

            bodyContainer.Controls.Add(txtBody);
            bodyContainer.Controls.Add(lblBodyHint);

            // Assemble controls in reverse Dock order for Fill
            this.Controls.Add(bodyContainer);
            if (attachmentsPanel != null) this.Controls.Add(attachmentsPanel);
            this.Controls.Add(footerPanel);
            this.Controls.Add(metaPanel);
            this.Controls.Add(headerPanel);
        }

        private static void AddMetaRow(TableLayoutPanel tbl, string label, string value, bool highlightWarning, bool boldValue = false)
        {
            int row = tbl.RowCount++;
            tbl.RowStyles.Add(new RowStyle(SizeType.AutoSize));

            tbl.Controls.Add(new Label
            {
                Text = label,
                AutoSize = true,
                ForeColor = Color.FromArgb(95, 105, 120),
                Font = new Font("Segoe UI", 8.75F, FontStyle.Bold),
                Margin = new Padding(0, 2, 6, 2)
            }, 0, row);

            tbl.Controls.Add(new Label
            {
                Text = value,
                AutoSize = true,
                MaximumSize = new Size(400, 0),
                ForeColor = highlightWarning ? Color.FromArgb(175, 55, 10) : Color.FromArgb(25, 32, 42),
                BackColor = highlightWarning ? Color.FromArgb(255, 242, 224) : Color.Transparent,
                Font = new Font("Segoe UI", 8.75F, boldValue ? FontStyle.Bold : FontStyle.Regular),
                Margin = new Padding(0, 2, 0, 2)
            }, 1, row);
        }

        private void PositionBottomRight()
        {
            var wa = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1920, 1080);
            int margin = 16;
            this.Location = new Point(
                Math.Max(wa.Left, wa.Right - this.Width - margin),
                Math.Max(wa.Top, wa.Bottom - this.Height - margin));
        }

        private void UpdateApproveButtonState()
        {
            if (_btnApprove == null || _btnApprove.IsDisposed) return;
            bool extOk = !_request.RequiresExternalAttachmentApproval || (_chkApproveExternalFiles?.Checked == true);
            _btnApprove.Enabled = _isArmed && extOk;
        }

        private void OnCountdownTick(object? sender, EventArgs e)
        {
            if (DateTimeOffset.UtcNow >= _request.ExpiresUtc || WorkstationLockDetector.IsWorkstationLocked())
            {
                Decision = WorkstationLockDetector.IsWorkstationLocked()
                    ? ApprovalDecision.WorkstationLocked
                    : ApprovalDecision.TimedOut;
                this.Close();
                return;
            }
            UpdateCountdownLabel();
        }

        private void UpdateCountdownLabel()
        {
            TimeSpan rem = _request.ExpiresUtc - DateTimeOffset.UtcNow;
            if (rem < TimeSpan.Zero) rem = TimeSpan.Zero;
            string formatted = $"{(int)rem.TotalMinutes}:{rem.Seconds:D2}";
            _lblCountdown.Text = Lang.Format(StringKeys.ApprovalCountdownFormat, formatted);
        }

        private void OnSystemSessionSwitch(object? sender, SessionSwitchEventArgs e)
        {
            if (e.Reason == SessionSwitchReason.SessionLock)
            {
                try
                {
                    if (this.IsHandleCreated && !this.IsDisposed)
                    {
                        this.BeginInvoke(new Action(() =>
                        {
                            Decision = ApprovalDecision.WorkstationLocked;
                            this.Close();
                        }));
                    }
                }
                catch { }
            }
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (Decision == ApprovalDecision.Pending && e.CloseReason == CloseReason.UserClosing)
            {
                Decision = ApprovalDecision.Reject;
            }
            base.OnFormClosing(e);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                try { SystemEvents.SessionSwitch -= OnSystemSessionSwitch; } catch { }
                _armingTimer?.Stop();
                _armingTimer?.Dispose();
                _countdownTimer?.Stop();
                _countdownTimer?.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
