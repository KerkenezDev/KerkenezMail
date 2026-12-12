using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Windows.Forms;
using KerkenezMail.Languages;
using KerkenezMail.Models;
using KerkenezMail.UI;

namespace KerkenezMail.Services
{
    public static class SendApprovalHost
    {
        public const string HostMutexName = @"Local\KerkenezMail_SendApprovalHost_Mutex";
        public const string WakeEventName = @"Local\KerkenezMail_SendApproval_WakeEvent";

        public static void Run()
        {
            using var hostMutex = new Mutex(true, HostMutexName, out bool createdNew);
            if (!createdNew)
            {
                try
                {
                    if (EventWaitHandle.TryOpenExisting(WakeEventName, out var wake))
                    {
                        using (wake) { wake.Set(); }
                    }
                }
                catch { }
                return;
            }

            try
            {
                var configService = new ConfigService();
                string langCode = string.IsNullOrWhiteSpace(configService.Settings.Language) ? "en" : configService.Settings.Language;
                LanguageManager.Instance.SetLanguage(langCode);

                ApplicationConfiguration.Initialize();
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);

                var mailDb = new MailDatabaseService(
                    ConfigService.MailDatabaseFilePath,
                    new MailDbKeyVaultService(ConfigService.MailDbKeyFilePath));
                var imapService = new ImapService();
                var smtpService = new SmtpService();
                var agentSettingsService = new AgentSettingsService();
                var draftService = new DraftService(mailDb, imapService, agentSettingsService);

                using var wakeEvt = new EventWaitHandle(false, EventResetMode.AutoReset, WakeEventName);

                while (true)
                {
                    mailDb.ExpireStalePendingSendRequests(DateTimeOffset.UtcNow);
                    var pending = mailDb.GetPendingSendRequests();
                    if (pending.Count == 0)
                    {
                        // Brief grace wait in case another request just arrived concurrently
                        if (!wakeEvt.WaitOne(250))
                        {
                            break;
                        }
                        mailDb.ExpireStalePendingSendRequests(DateTimeOffset.UtcNow);
                        pending = mailDb.GetPendingSendRequests();
                        if (pending.Count == 0) break;
                    }

                    var current = pending[0];
                    var accounts = configService.GetAccounts();
                    var account = accounts.FirstOrDefault(a =>
                        string.Equals(a.Id, current.AccountId, StringComparison.OrdinalIgnoreCase));

                    if (WorkstationLockDetector.IsWorkstationLocked())
                    {
                        SaveAsAgentDraftAndResolve(
                            mailDb, draftService, current, account,
                            SendRequestStatus.RejectedLocked, "kmail-locked",
                            "Workstation locked; auto-rejected and saved as an agent draft.");
                        continue;
                    }

                    ApprovalDecision decision;
                    using (var form = new SendApprovalForm(current, pending.Count))
                    using (var ctx = new ApplicationContext())
                    {
                        form.FormClosed += (s, e) => ctx.ExitThread();
                        form.ShowNonActivating();
                        Application.Run(ctx);
                        decision = form.Decision;
                    }

                    if (decision == ApprovalDecision.RejectAllAndPause)
                    {
                        mailDb.RejectAllPendingSendRequestsAndPause(
                            TimeSpan.FromMinutes(15),
                            "User rejected all pending sends and paused agent sending for 15 minutes.");
                        break;
                    }

                    ResolveSingleDecision(mailDb, draftService, smtpService, configService, current, account, decision);
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[SendApprovalHost] Fatal error: {ex.Message}");
            }
            finally
            {
                MailDatabaseService.ReleaseNativePools();
                try { hostMutex.ReleaseMutex(); } catch { }
            }
        }

        private static void ResolveSingleDecision(
            MailDatabaseService mailDb,
            DraftService draftService,
            SmtpService smtpService,
            ConfigService configService,
            AgentSendRequest current,
            EmailAccount? account,
            ApprovalDecision decision)
        {
            switch (decision)
            {
                case ApprovalDecision.Approve:
                {
                    if (account == null)
                    {
                        mailDb.UpdateSendRequestResolution(current.Id, SendRequestStatus.Failed, "Sending account no longer exists.");
                        mailDb.LogAgentActivity(current.Source, "send_email", current.AccountEmail, "error", "Sending account missing on approve.");
                        MailDatabaseService.SignalSendRequestDone(current.Id);
                        return;
                    }

                    if (!mailDb.TryClaimSendRequestForSending(current.Id, DateTimeOffset.UtcNow))
                    {
                        MailDatabaseService.SignalSendRequestDone(current.Id);
                        return;
                    }

                    var smtpDraft = KmailAgentService.BuildSendMailDraft(account, current);
                    var appSettings = configService.LoadConfig();
                    var (ok, msg) = smtpService.SendEmailAsync(smtpDraft, appSettings.SaveSentEmailsToImap).GetAwaiter().GetResult();

                    if (ok)
                    {
                        mailDb.UpdateSendRequestResolution(current.Id, SendRequestStatus.Sent, msg, current.SourceDraftId);
                        if (!string.IsNullOrWhiteSpace(current.SourceDraftId))
                        {
                            try { draftService.DeleteDraftAsync(current.SourceDraftId, account).GetAwaiter().GetResult(); } catch { }
                        }
                        mailDb.LogAgentActivity(current.Source, "send_approved", account.Email, "allowed", $"Approved & sent to {current.To} ('{current.Subject}')");
                    }
                    else
                    {
                        mailDb.UpdateSendRequestResolution(current.Id, SendRequestStatus.Failed, msg);
                        mailDb.LogAgentActivity(current.Source, "send_approved", account.Email, "error", $"Send failed: {msg}");
                    }

                    MailDatabaseService.SignalExternalChange();
                    MailDatabaseService.SignalSendRequestDone(current.Id);
                    break;
                }

                case ApprovalDecision.EditInApp:
                {
                    string? draftId = SaveAsAgentDraftAndResolve(
                        mailDb, draftService, current, account,
                        SendRequestStatus.OpenedAsDraft, "kmail-edit",
                        "User chose 'Edit in Kerkenez Mail'; saved as an agent draft.");

                    if (!string.IsNullOrWhiteSpace(draftId))
                    {
                        try
                        {
                            Process.Start(new ProcessStartInfo
                            {
                                FileName = Application.ExecutablePath,
                                Arguments = $"--open-draft \"{draftId}\"",
                                UseShellExecute = false
                            });
                        }
                        catch { }
                    }
                    break;
                }

                case ApprovalDecision.TimedOut:
                    SaveAsAgentDraftAndResolve(
                        mailDb, draftService, current, account,
                        SendRequestStatus.TimedOut, "kmail-timeout",
                        "Approval timed out; saved as an agent draft.");
                    break;

                case ApprovalDecision.WorkstationLocked:
                    SaveAsAgentDraftAndResolve(
                        mailDb, draftService, current, account,
                        SendRequestStatus.RejectedLocked, "kmail-locked",
                        "Workstation locked; auto-rejected and saved as an agent draft.");
                    break;

                default: // Reject
                    mailDb.UpdateSendRequestResolution(current.Id, SendRequestStatus.Rejected, "User rejected the send request.");
                    mailDb.LogAgentActivity(current.Source, "send_rejected", current.AccountEmail, "denied", $"Rejected send {current.Id} -> {current.To}");
                    MailDatabaseService.SignalExternalChange();
                    MailDatabaseService.SignalSendRequestDone(current.Id);
                    break;
            }
        }

        private static string? SaveAsAgentDraftAndResolve(
            MailDatabaseService mailDb,
            DraftService draftService,
            AgentSendRequest current,
            EmailAccount? account,
            SendRequestStatus finalStatus,
            string createdBy,
            string message)
        {
            var draft = MailDatabaseService.BuildAgentDraftFromSendRequest(current, createdBy);
            if (account != null)
            {
                draftService.SaveDraftAsync(draft, account, syncToServerIfEnabled: false).GetAwaiter().GetResult();
            }
            else
            {
                mailDb.UpsertDraft(draft);
            }

            mailDb.UpdateSendRequestResolution(current.Id, finalStatus, message, draft.Id);
            mailDb.LogAgentActivity(current.Source, $"send_{finalStatus.ToString().ToLowerInvariant()}", current.AccountEmail, "denied", $"{message} (draft {draft.Id})");
            MailDatabaseService.SignalExternalChange();
            MailDatabaseService.SignalSendRequestDone(current.Id);
            return draft.Id;
        }
    }
}
