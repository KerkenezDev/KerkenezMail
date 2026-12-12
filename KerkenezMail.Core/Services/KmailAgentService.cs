using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;
using KerkenezMail.Models;

namespace KerkenezMail.Services
{
    public sealed class AgentResult<T>
    {
        public bool Success { get; init; }
        public bool PolicyDenied { get; init; }
        public string Message { get; init; } = string.Empty;
        public T? Data { get; init; }

        public static AgentResult<T> Ok(T data, string message = "OK") =>
            new AgentResult<T> { Success = true, PolicyDenied = false, Message = message, Data = data };

        public static AgentResult<T> Denied(string reason) =>
            new AgentResult<T> { Success = false, PolicyDenied = true, Message = reason };

        public static AgentResult<T> DeniedWithData(string reason, T data) =>
            new AgentResult<T> { Success = false, PolicyDenied = true, Message = reason, Data = data };

        public static AgentResult<T> Fail(string error) =>
            new AgentResult<T> { Success = false, PolicyDenied = false, Message = error };
    }

    public sealed class SendEmailResultDto
    {
        public string RequestId { get; init; } = string.Empty;
        public string Status { get; init; } = string.Empty;
        public string Message { get; init; } = string.Empty;
        public string? SavedDraftId { get; init; }
        public DateTimeOffset? ExpiresUtc { get; init; }
        public DateTimeOffset? ResolvedUtc { get; init; }
        public bool RequiresExternalAttachmentApproval { get; init; }
    }

    public sealed class SafeAccountSummary
    {
        public string Id { get; init; } = string.Empty;
        public string Name { get; init; } = string.Empty;
        public string Email { get; init; } = string.Empty;
        public string Provider { get; init; } = string.Empty;
        public bool IsEnabled { get; init; }
        public bool AllowReadAndDraft { get; init; }
        public bool AllowSend { get; init; }
    }

    public sealed class AgentStatusInfo
    {
        public string Version { get; init; } = string.Empty;
        public bool KmailEnabled { get; init; }
        public string EffectiveSendMode { get; init; } = "DraftsOnly";
        public string ConfiguredSendMode { get; init; } = "DraftsOnly";
        public bool AllowSafeIncomingAttachmentDownloads { get; init; }
        public int MaxIncomingAttachmentSizeMb { get; init; }
        public bool SyncDraftsToImap { get; init; }
        public int AccessibleAccountCount { get; init; }
        public int TotalAccountCount { get; init; }
        public DateTimeOffset? SendPausedUntilUtc { get; init; }
        public int SendsInLastHour { get; init; }
        public int MaxSendsPerHour { get; init; }
        public int PendingApprovalCount { get; init; }
        public string DatabasePath { get; init; } = string.Empty;
        public string SuiteCliBinPath { get; init; } = string.Empty;
    }

    public sealed class EmailHeaderDto
    {
        public string AccountId { get; init; } = string.Empty;
        public string AccountEmail { get; init; } = string.Empty;
        public string Folder { get; init; } = string.Empty;
        public uint Uid { get; init; }
        public string Subject { get; init; } = string.Empty;
        public string Sender { get; init; } = string.Empty;
        public DateTimeOffset Date { get; init; }
        public bool IsRead { get; init; }
        public bool IsArchived { get; init; }
        public int? Priority { get; init; }
        public string Summary { get; init; } = string.Empty;
        public bool HasAttachments { get; init; }
        public int AttachmentCount { get; init; }
        public string? MessageId { get; init; }
    }

    public sealed class EmailDetailDto
    {
        public string AccountId { get; init; } = string.Empty;
        public string AccountEmail { get; init; } = string.Empty;
        public string Folder { get; init; } = string.Empty;
        public uint Uid { get; init; }
        public string Subject { get; init; } = string.Empty;
        public string Sender { get; init; } = string.Empty;
        public DateTimeOffset Date { get; init; }
        public bool IsRead { get; init; }
        public string? MessageId { get; init; }
        public string? InReplyTo { get; init; }
        public List<string> References { get; init; } = new();
        public string Summary { get; init; } = string.Empty;
        public string BodyText { get; init; } = string.Empty;
        public List<EmailAttachmentInfo> Attachments { get; init; } = new();
        public List<EmailLink> Links { get; init; } = new();
        public string Source { get; init; } = "cache";
    }

    /// <summary>
    /// Shared business service for both kmail CLI and kmail MCP server.
    /// Guarantees identical policy checks, account isolation, and audit logging.
    /// </summary>
    public sealed class KmailAgentService
    {
        private readonly ConfigService _configService;
        private readonly MailDatabaseService _mailDb;
        private readonly ImapService _imapService;
        private readonly AgentSettingsService _agentSettingsService;
        private readonly DraftService _draftService;
        private readonly SmtpService _smtpService;
        private readonly bool _bypassEnableCheck;

        public Func<string, bool>? LaunchApprovalHostOverride { get; set; }

        public KmailAgentService(
            ConfigService configService,
            MailDatabaseService mailDb,
            ImapService imapService,
            AgentSettingsService agentSettingsService,
            DraftService draftService,
            bool bypassEnableCheck = false,
            SmtpService? smtpService = null)
        {
            _configService = configService;
            _mailDb = mailDb;
            _imapService = imapService;
            _agentSettingsService = agentSettingsService;
            _draftService = draftService;
            _smtpService = smtpService ?? new SmtpService();
            _bypassEnableCheck = bypassEnableCheck;
        }

        public static KmailAgentService CreateDefault()
        {
            var config = new ConfigService();
            var db = new MailDatabaseService(ConfigService.MailDatabaseFilePath, new MailDbKeyVaultService(ConfigService.MailDbKeyFilePath));
            var imap = new ImapService();
            var agentSettings = new AgentSettingsService(ConfigService.AgentPolicyFilePath);
            var drafts = new DraftService(db, imap, agentSettings);
            var smtp = new SmtpService();
            return new KmailAgentService(config, db, imap, agentSettings, drafts, false, smtp);
        }

        public AgentResult<AgentStatusInfo> GetStatus(string source)
        {
            _mailDb.ExpireStalePendingSendRequests(DateTimeOffset.UtcNow);
            var settings = _agentSettingsService.Load();
            var accounts = _configService.GetAccounts();
            var accessible = accounts.Where(a => AgentPolicyService.CheckAccountReadAccess(settings, a).Allowed).ToList();
            DateTimeOffset? pausedUntil = _mailDb.GetAgentSendPausedUntilUtc();
            if (pausedUntil.HasValue && pausedUntil.Value <= DateTimeOffset.UtcNow) pausedUntil = null;

            var info = new AgentStatusInfo
            {
                Version = ConfigService.GetCurrentVersion(),
                KmailEnabled = settings.KmailEnabled,
                EffectiveSendMode = settings.SendMode.ToString(),
                ConfiguredSendMode = settings.SendMode.ToString(),
                AllowSafeIncomingAttachmentDownloads = settings.AllowSafeIncomingAttachmentDownloads,
                MaxIncomingAttachmentSizeMb = settings.MaxIncomingAttachmentSizeMb,
                SyncDraftsToImap = settings.SyncDraftsToImap,
                AccessibleAccountCount = accessible.Count,
                TotalAccountCount = accounts.Count,
                SendPausedUntilUtc = pausedUntil,
                SendsInLastHour = _mailDb.CountSentRequestsSince(DateTimeOffset.UtcNow.AddHours(-1)),
                MaxSendsPerHour = settings.MaxSendsPerHour,
                PendingApprovalCount = _mailDb.CountPendingSendRequests(),
                DatabasePath = _mailDb.DatabaseFilePath,
                SuiteCliBinPath = ConfigService.KmailExePath
            };

            _mailDb.LogAgentActivity(source, "get_status", null, "allowed", $"Checked status (enabled={settings.KmailEnabled}, mode={settings.SendMode})");
            return AgentResult<AgentStatusInfo>.Ok(info);
        }

        public AgentResult<List<SafeAccountSummary>> ListAccounts(string source)
        {
            var settings = _agentSettingsService.Load();
            var enabledCheck = AgentPolicyService.CheckKmailEnabled(settings, _bypassEnableCheck);
            if (!enabledCheck.Allowed)
            {
                _mailDb.LogAgentActivity(source, "list_accounts", null, "denied", enabledCheck.DenialReason!);
                return AgentResult<List<SafeAccountSummary>>.Denied(enabledCheck.DenialReason!);
            }

            var accounts = _configService.GetAccounts();
            var list = accounts
                .Where(a => AgentPolicyService.CheckAccountReadAccess(settings, a).Allowed)
                .Select(a =>
                {
                    var perm = settings.GetAccountPermission(a.Id);
                    return new SafeAccountSummary
                    {
                        Id = a.Id,
                        Name = a.Name,
                        Email = a.Email,
                        Provider = a.Provider,
                        IsEnabled = a.IsEnabled,
                        AllowReadAndDraft = perm.AllowReadAndDraft,
                        AllowSend = perm.AllowSend
                    };
                }).ToList();

            _mailDb.LogAgentActivity(source, "list_accounts", null, "allowed", $"Listed {list.Count} accessible account(s)");
            return AgentResult<List<SafeAccountSummary>>.Ok(list);
        }

        public async Task<AgentResult<List<EmailHeaderDto>>> ListEmailsAsync(
            string source,
            MailFolderType folder = MailFolderType.Inbox,
            string? accountQuery = null,
            bool unreadOnly = false,
            int limit = 25,
            bool syncFirst = false,
            CancellationToken ct = default)
        {
            var settings = _agentSettingsService.Load();
            var enabledCheck = AgentPolicyService.CheckKmailEnabled(settings, _bypassEnableCheck);
            if (!enabledCheck.Allowed)
            {
                _mailDb.LogAgentActivity(source, "list_emails", null, "denied", enabledCheck.DenialReason!);
                return AgentResult<List<EmailHeaderDto>>.Denied(enabledCheck.DenialReason!);
            }

            var targetAccounts = ResolveAuthorizedAccounts(settings, accountQuery, out string? resolveError, out bool denied);
            if (resolveError != null)
            {
                _mailDb.LogAgentActivity(source, "list_emails", accountQuery, denied ? "denied" : "error", resolveError);
                return denied ? AgentResult<List<EmailHeaderDto>>.Denied(resolveError) : AgentResult<List<EmailHeaderDto>>.Fail(resolveError);
            }

            var appSettings = _configService.LoadConfig();
            if (syncFirst)
            {
                foreach (var acc in targetAccounts)
                {
                    try
                    {
                        var synced = await _imapService.SyncAccountFolderAsync(acc, appSettings, _mailDb, ct: ct, folderType: folder);
                        if (appSettings.IsFolderDatabaseEnabled(folder) && synced.Count > 0)
                        {
                            _mailDb.UpsertEmailsBatch(synced, appSettings.GetFolderRetentionDays(folder));
                        }
                    }
                    catch { }
                }
            }

            limit = Math.Clamp(limit, 1, 200);
            var headers = _mailDb.LoadFolderHeaders(folder, targetAccounts, 0, unreadOnly)
                .OrderByDescending(e => e.Date)
                .Take(limit)
                .Select(ToHeaderDto)
                .ToList();

            string msg = headers.Count == 0 && !syncFirst
                ? $"Local cache is empty for {folder}; pass sync_first=true / --sync to fetch from IMAP."
                : $"Listed {headers.Count} email(s) in {folder}.";

            _mailDb.LogAgentActivity(source, "list_emails", accountQuery, "allowed", $"Listed {headers.Count} email(s) in {folder}");
            return AgentResult<List<EmailHeaderDto>>.Ok(headers, msg);
        }

        public async Task<AgentResult<List<EmailHeaderDto>>> SearchEmailsAsync(
            string source,
            string? query = null,
            string? accountQuery = null,
            MailFolderType? folder = null,
            string? sender = null,
            string? subject = null,
            DateTimeOffset? sinceUtc = null,
            DateTimeOffset? beforeUtc = null,
            bool unreadOnly = false,
            bool includeServer = false,
            int limit = 25,
            CancellationToken ct = default)
        {
            var settings = _agentSettingsService.Load();
            var enabledCheck = AgentPolicyService.CheckKmailEnabled(settings, _bypassEnableCheck);
            if (!enabledCheck.Allowed)
            {
                _mailDb.LogAgentActivity(source, "search_emails", null, "denied", enabledCheck.DenialReason!);
                return AgentResult<List<EmailHeaderDto>>.Denied(enabledCheck.DenialReason!);
            }

            var targetAccounts = ResolveAuthorizedAccounts(settings, accountQuery, out string? resolveError, out bool denied);
            if (resolveError != null)
            {
                _mailDb.LogAgentActivity(source, "search_emails", accountQuery, denied ? "denied" : "error", resolveError);
                return denied ? AgentResult<List<EmailHeaderDto>>.Denied(resolveError) : AgentResult<List<EmailHeaderDto>>.Fail(resolveError);
            }

            limit = Math.Clamp(limit, 1, 100);
            var cached = _mailDb.SearchCachedEmails(targetAccounts, query, sender, subject, folder, sinceUtc, beforeUtc, unreadOnly, limit, searchBodies: true);
            var combined = new Dictionary<string, EmailItem>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in cached)
            {
                combined[$"{item.AccountId}:{(int)item.Folder}:{item.UniqueId}"] = item;
            }

            if (includeServer)
            {
                var targetFolder = folder ?? MailFolderType.Inbox;
                foreach (var acc in targetAccounts)
                {
                    try
                    {
                        var serverMatches = await _imapService.SearchServerEmailsAsync(
                            acc, targetFolder, query, sender, subject, sinceUtc, beforeUtc, unreadOnly, limit, null, ct);
                        foreach (var sm in serverMatches)
                        {
                            string key = $"{sm.AccountId}:{(int)sm.Folder}:{sm.UniqueId}";
                            if (!combined.ContainsKey(key))
                            {
                                combined[key] = sm;
                            }
                        }
                    }
                    catch { }
                }
            }

            var results = combined.Values
                .OrderByDescending(e => e.Date)
                .Take(limit)
                .Select(ToHeaderDto)
                .ToList();

            string msg = results.Count == 0 && !includeServer
                ? "No matches in local cache. Pass include_server=true / --server to search older IMAP history."
                : $"Found {results.Count} matching email(s).";

            _mailDb.LogAgentActivity(source, "search_emails", accountQuery, "allowed", $"Search returned {results.Count} match(es)");
            return AgentResult<List<EmailHeaderDto>>.Ok(results, msg);
        }

        public async Task<AgentResult<EmailDetailDto>> GetEmailAsync(
            string source,
            string accountQuery,
            uint uid,
            MailFolderType folder = MailFolderType.Inbox,
            bool fetchFromServerIfMissing = true,
            CancellationToken ct = default)
        {
            var settings = _agentSettingsService.Load();
            var enabledCheck = AgentPolicyService.CheckKmailEnabled(settings, _bypassEnableCheck);
            if (!enabledCheck.Allowed)
            {
                _mailDb.LogAgentActivity(source, "get_email", accountQuery, "denied", enabledCheck.DenialReason!);
                return AgentResult<EmailDetailDto>.Denied(enabledCheck.DenialReason!);
            }

            var account = FindAccount(accountQuery);
            var access = AgentPolicyService.CheckAccountReadAccess(settings, account);
            if (!access.Allowed)
            {
                _mailDb.LogAgentActivity(source, "get_email", account?.Email ?? accountQuery, "denied", access.DenialReason!);
                return AgentResult<EmailDetailDto>.Denied(access.DenialReason!);
            }

            var cached = _mailDb.GetEmailByUid(account!.Id, folder, uid, account, loadBody: true);
            string originSource = "cache";

            if ((cached == null || !cached.IsBodyLoaded) && fetchFromServerIfMissing)
            {
                try
                {
                    var live = await _imapService.FetchSingleEmailByUidAsync(account, uid, folder, null, ct);
                    if (live != null)
                    {
                        if (cached != null)
                        {
                            live.Summary = cached.Summary;
                            live.Priority = cached.Priority;
                            live.Status = cached.Status;
                        }
                        cached = live;
                        originSource = "imap";

                        var appSettings = _configService.LoadConfig();
                        if (appSettings.IsFolderDatabaseEnabled(folder))
                        {
                            _mailDb.UpsertEmail(live, appSettings.GetFolderRetentionDays(folder));
                            MailDatabaseService.SignalExternalChange();
                        }
                    }
                }
                catch (Exception ex)
                {
                    if (cached == null)
                    {
                        _mailDb.LogAgentActivity(source, "get_email", account.Email, "error", $"UID {uid}: {ex.Message}");
                        return AgentResult<EmailDetailDto>.Fail($"Failed to load email UID {uid}: {ex.Message}");
                    }
                }
            }

            if (cached == null)
            {
                _mailDb.LogAgentActivity(source, "get_email", account.Email, "error", $"UID {uid} not found in {folder}");
                return AgentResult<EmailDetailDto>.Fail($"Email UID {uid} not found in {folder}.");
            }

            string body = !string.IsNullOrWhiteSpace(cached.CleanBody)
                ? cached.CleanBody
                : (!string.IsNullOrWhiteSpace(cached.DisplayBody) ? cached.DisplayBody : cached.RawBody);

            var detail = new EmailDetailDto
            {
                AccountId = cached.AccountId,
                AccountEmail = cached.AccountEmail,
                Folder = cached.Folder.ToString(),
                Uid = cached.UniqueId,
                Subject = cached.Subject,
                Sender = cached.Sender,
                Date = cached.Date,
                IsRead = cached.IsRead,
                MessageId = cached.MessageId,
                InReplyTo = cached.InReplyTo,
                References = cached.References ?? new List<string>(),
                Summary = cached.Summary ?? string.Empty,
                BodyText = body ?? string.Empty,
                Attachments = cached.Attachments ?? new List<EmailAttachmentInfo>(),
                Links = cached.ExtractedLinks ?? new List<EmailLink>(),
                Source = originSource
            };

            _mailDb.LogAgentActivity(source, "get_email", account.Email, "allowed", $"Read UID {uid} ({folder}, {originSource})");
            return AgentResult<EmailDetailDto>.Ok(detail);
        }

        public async Task<AgentResult<int>> SyncFolderAsync(
            string source,
            MailFolderType folder = MailFolderType.Inbox,
            string? accountQuery = null,
            CancellationToken ct = default)
        {
            var settings = _agentSettingsService.Load();
            var enabledCheck = AgentPolicyService.CheckKmailEnabled(settings, _bypassEnableCheck);
            if (!enabledCheck.Allowed)
            {
                _mailDb.LogAgentActivity(source, "sync_folder", accountQuery, "denied", enabledCheck.DenialReason!);
                return AgentResult<int>.Denied(enabledCheck.DenialReason!);
            }

            var targetAccounts = ResolveAuthorizedAccounts(settings, accountQuery, out string? resolveError, out bool denied);
            if (resolveError != null)
            {
                _mailDb.LogAgentActivity(source, "sync_folder", accountQuery, denied ? "denied" : "error", resolveError);
                return denied ? AgentResult<int>.Denied(resolveError) : AgentResult<int>.Fail(resolveError);
            }

            var appSettings = _configService.LoadConfig();
            int total = 0;
            foreach (var acc in targetAccounts)
            {
                var synced = await _imapService.SyncAccountFolderAsync(acc, appSettings, _mailDb, ct: ct, folderType: folder);
                if (appSettings.IsFolderDatabaseEnabled(folder) && synced.Count > 0)
                {
                    _mailDb.UpsertEmailsBatch(synced, appSettings.GetFolderRetentionDays(folder));
                }
                total += synced.Count;
            }

            MailDatabaseService.SignalExternalChange();
            _mailDb.LogAgentActivity(source, "sync_folder", accountQuery, "allowed", $"Synced {total} message(s) in {folder}");
            return AgentResult<int>.Ok(total, $"Synced {total} email(s) across {targetAccounts.Count} account(s).");
        }

        public async Task<AgentResult<List<EmailAttachmentInfo>>> ListAttachmentsAsync(
            string source,
            string accountQuery,
            uint uid,
            MailFolderType folder = MailFolderType.Inbox,
            CancellationToken ct = default)
        {
            var detailRes = await GetEmailAsync(source, accountQuery, uid, folder, fetchFromServerIfMissing: true, ct);
            if (!detailRes.Success)
            {
                return detailRes.PolicyDenied
                    ? AgentResult<List<EmailAttachmentInfo>>.Denied(detailRes.Message)
                    : AgentResult<List<EmailAttachmentInfo>>.Fail(detailRes.Message);
            }

            return AgentResult<List<EmailAttachmentInfo>>.Ok(detailRes.Data!.Attachments);
        }

        public async Task<AgentResult<string>> DownloadSafeAttachmentAsync(
            string source,
            string accountQuery,
            uint uid,
            MailFolderType folder,
            int? partIndex,
            string? fileName,
            CancellationToken ct = default)
        {
            var settings = _agentSettingsService.Load();
            var enabledCheck = AgentPolicyService.CheckKmailEnabled(settings, _bypassEnableCheck);
            if (!enabledCheck.Allowed)
            {
                _mailDb.LogAgentActivity(source, "download_attachment", accountQuery, "denied", enabledCheck.DenialReason!);
                return AgentResult<string>.Denied(enabledCheck.DenialReason!);
            }

            var account = FindAccount(accountQuery);
            var access = AgentPolicyService.CheckAccountReadAccess(settings, account);
            if (!access.Allowed)
            {
                _mailDb.LogAgentActivity(source, "download_attachment", account?.Email ?? accountQuery, "denied", access.DenialReason!);
                return AgentResult<string>.Denied(access.DenialReason!);
            }

            var detailRes = await GetEmailAsync(source, account!.Id, uid, folder, fetchFromServerIfMissing: true, ct);
            if (!detailRes.Success || detailRes.Data == null)
            {
                return AgentResult<string>.Fail(detailRes.Message);
            }

            EmailAttachmentInfo? match = null;
            if (partIndex.HasValue)
            {
                match = detailRes.Data.Attachments.FirstOrDefault(a => a.PartIndex == partIndex.Value);
            }
            if (match == null && !string.IsNullOrWhiteSpace(fileName))
            {
                match = detailRes.Data.Attachments.FirstOrDefault(a =>
                    string.Equals(a.FileName, fileName, StringComparison.OrdinalIgnoreCase));
            }

            if (match == null)
            {
                return AgentResult<string>.Fail("Requested attachment was not found on this email.");
            }

            var policyCheck = AgentPolicyService.CheckIncomingAttachmentDownload(settings, match.FileName, match.FileSizeBytes);
            if (!policyCheck.Allowed)
            {
                _mailDb.LogAgentActivity(source, "download_attachment", account.Email, "denied", $"{match.FileName}: {policyCheck.DenialReason}");
                return AgentResult<string>.Denied(policyCheck.DenialReason!);
            }

            string safeName = AgentPolicyService.SanitizeSafeFileName(match.FileName);
            string targetDir = Path.Combine(ConfigService.AgentAttachmentTempFolder, account.Id, uid.ToString());
            Directory.CreateDirectory(targetDir);
            string targetPath = Path.Combine(targetDir, safeName);

            var (ok, msg) = await _imapService.DownloadAttachmentAsync(
                account, uid, match.PartIndex, match.FileName, targetPath, null, ct, folder, match.PartSpecifier);

            if (!ok)
            {
                _mailDb.LogAgentActivity(source, "download_attachment", account.Email, "error", $"{safeName}: {msg}");
                return AgentResult<string>.Fail(msg);
            }

            // Verify actual downloaded file size against cap
            var fi = new FileInfo(targetPath);
            var sizeRecheck = AgentPolicyService.CheckIncomingAttachmentDownload(settings, safeName, fi.Length);
            if (!sizeRecheck.Allowed)
            {
                try { fi.Delete(); } catch { }
                _mailDb.LogAgentActivity(source, "download_attachment", account.Email, "denied", $"{safeName}: {sizeRecheck.DenialReason}");
                return AgentResult<string>.Denied(sizeRecheck.DenialReason!);
            }

            _mailDb.LogAgentActivity(source, "download_attachment", account.Email, "allowed", $"Downloaded safe attachment '{safeName}' ({fi.Length} bytes)");
            return AgentResult<string>.Ok(targetPath, $"Saved safe attachment to '{targetPath}'.");
        }

        public async Task<AgentResult<string>> TriageEmailsAsync(
            string source,
            string action,
            string accountQuery,
            IEnumerable<uint> uids,
            MailFolderType folder = MailFolderType.Inbox,
            CancellationToken ct = default)
        {
            var settings = _agentSettingsService.Load();
            var enabledCheck = AgentPolicyService.CheckKmailEnabled(settings, _bypassEnableCheck);
            if (!enabledCheck.Allowed)
            {
                _mailDb.LogAgentActivity(source, "triage_emails", accountQuery, "denied", enabledCheck.DenialReason!);
                return AgentResult<string>.Denied(enabledCheck.DenialReason!);
            }

            var triageCheck = AgentPolicyService.CheckTriageAction(action, folder);
            if (!triageCheck.Allowed)
            {
                _mailDb.LogAgentActivity(source, "triage_emails", accountQuery, "denied", triageCheck.DenialReason!);
                return AgentResult<string>.Denied(triageCheck.DenialReason!);
            }

            var account = FindAccount(accountQuery);
            var access = AgentPolicyService.CheckAccountReadAccess(settings, account);
            if (!access.Allowed)
            {
                _mailDb.LogAgentActivity(source, "triage_emails", account?.Email ?? accountQuery, "denied", access.DenialReason!);
                return AgentResult<string>.Denied(access.DenialReason!);
            }

            var uidList = uids.Where(u => u > 0).Distinct().ToList();
            if (uidList.Count == 0)
            {
                return AgentResult<string>.Fail("At least one valid message UID is required.");
            }

            string normAction = AgentPolicyService.NormalizeTriageAction(action);
            bool ok;
            string msg;

            switch (normAction)
            {
                case "mark_read":
                    (ok, msg) = await _imapService.SetReadStatusAsync(account!, uidList, folder, isRead: true, null, ct);
                    if (ok) _mailDb.UpdateEmailReadStatus(account!.Id, folder, uidList, isRead: true);
                    break;

                case "mark_unread":
                    (ok, msg) = await _imapService.SetReadStatusAsync(account!, uidList, folder, isRead: false, null, ct);
                    if (ok) _mailDb.UpdateEmailReadStatus(account!.Id, folder, uidList, isRead: false);
                    break;

                case "archive":
                    (ok, msg) = await _imapService.SafeArchiveEmailsAsync(account!, uidList, folder, null, ct);
                    if (ok) _mailDb.DeleteEmails(account!.Id, folder, uidList);
                    break;

                case "move_to_inbox":
                    (ok, msg) = await _imapService.SafeMoveToInboxAsync(account!, uidList, folder, null, ct);
                    if (ok) _mailDb.DeleteEmails(account!.Id, folder, uidList);
                    break;

                case "move_to_trash":
                    (ok, msg) = await _imapService.SafeMoveToTrashAsync(account!, uidList, folder, null, ct);
                    if (ok) _mailDb.DeleteEmails(account!.Id, folder, uidList);
                    break;

                default:
                    return AgentResult<string>.Denied($"Unsupported triage action '{action}'.");
            }

            if (ok)
            {
                MailDatabaseService.SignalExternalChange();
                MailDatabaseService.SignalTrayUnreadSync();
                _mailDb.LogAgentActivity(source, $"triage:{normAction}", account!.Email, "allowed", $"{msg} (UIDs: {string.Join(",", uidList)})");
                return AgentResult<string>.Ok(msg, msg);
            }

            _mailDb.LogAgentActivity(source, $"triage:{normAction}", account!.Email, "error", msg);
            return AgentResult<string>.Fail(msg);
        }

        public async Task<AgentResult<List<MailDraft>>> ListDraftsAsync(
            string source,
            string? accountQuery = null,
            bool includeServerDrafts = false,
            CancellationToken ct = default)
        {
            var settings = _agentSettingsService.Load();
            var enabledCheck = AgentPolicyService.CheckKmailEnabled(settings, _bypassEnableCheck);
            if (!enabledCheck.Allowed)
            {
                _mailDb.LogAgentActivity(source, "list_drafts", accountQuery, "denied", enabledCheck.DenialReason!);
                return AgentResult<List<MailDraft>>.Denied(enabledCheck.DenialReason!);
            }

            var targetAccounts = ResolveAuthorizedAccounts(settings, accountQuery, out string? resolveError, out bool denied);
            if (resolveError != null)
            {
                _mailDb.LogAgentActivity(source, "list_drafts", accountQuery, denied ? "denied" : "error", resolveError);
                return denied ? AgentResult<List<MailDraft>>.Denied(resolveError) : AgentResult<List<MailDraft>>.Fail(resolveError);
            }

            var allowedAccountIds = new HashSet<string>(targetAccounts.Select(a => a.Id), StringComparer.OrdinalIgnoreCase);
            string? singleAccId = !string.IsNullOrWhiteSpace(accountQuery) && targetAccounts.Count == 1 ? targetAccounts[0].Id : null;
            var allDrafts = await _draftService.ListDraftsAsync(targetAccounts, singleAccId, null, includeServerDrafts, null, ct);
            var filtered = allDrafts.Where(d => allowedAccountIds.Contains(d.AccountId)).ToList();

            _mailDb.LogAgentActivity(source, "list_drafts", accountQuery, "allowed", $"Listed {filtered.Count} draft(s)");
            return AgentResult<List<MailDraft>>.Ok(filtered);
        }

        public AgentResult<MailDraft> GetDraft(string source, string draftId)
        {
            var settings = _agentSettingsService.Load();
            var enabledCheck = AgentPolicyService.CheckKmailEnabled(settings, _bypassEnableCheck);
            if (!enabledCheck.Allowed)
            {
                _mailDb.LogAgentActivity(source, "get_draft", null, "denied", enabledCheck.DenialReason!);
                return AgentResult<MailDraft>.Denied(enabledCheck.DenialReason!);
            }

            var draft = _draftService.GetDraft(draftId);
            if (draft == null)
            {
                return AgentResult<MailDraft>.Fail($"Draft '{draftId}' was not found.");
            }

            var account = FindAccount(draft.AccountId);
            var access = AgentPolicyService.CheckAccountReadAccess(settings, account);
            if (!access.Allowed)
            {
                _mailDb.LogAgentActivity(source, "get_draft", account?.Email, "denied", access.DenialReason!);
                return AgentResult<MailDraft>.Denied(access.DenialReason!);
            }

            _mailDb.LogAgentActivity(source, "get_draft", account?.Email, "allowed", $"Read draft {draft.Id}");
            return AgentResult<MailDraft>.Ok(draft);
        }

        public async Task<AgentResult<MailDraft>> CreateDraftAsync(
            string source,
            string accountQuery,
            string? to = null,
            string? cc = null,
            string? bcc = null,
            string? subject = null,
            string? bodyMarkdown = null,
            uint? replyToUid = null,
            MailFolderType replyFolder = MailFolderType.Inbox,
            bool sendAsPlaintextOnly = false,
            CancellationToken ct = default)
        {
            var settings = _agentSettingsService.Load();
            var enabledCheck = AgentPolicyService.CheckKmailEnabled(settings, _bypassEnableCheck);
            if (!enabledCheck.Allowed)
            {
                _mailDb.LogAgentActivity(source, "create_draft", accountQuery, "denied", enabledCheck.DenialReason!);
                return AgentResult<MailDraft>.Denied(enabledCheck.DenialReason!);
            }

            var account = FindAccount(accountQuery);
            var access = AgentPolicyService.CheckAccountReadAccess(settings, account);
            if (!access.Allowed)
            {
                _mailDb.LogAgentActivity(source, "create_draft", account?.Email ?? accountQuery, "denied", access.DenialReason!);
                return AgentResult<MailDraft>.Denied(access.DenialReason!);
            }

            string finalTo = to ?? string.Empty;
            string finalSubject = subject ?? string.Empty;
            string? inReplyTo = null;
            var references = new List<string>();
            bool isReply = false;

            if (replyToUid.HasValue && replyToUid.Value > 0)
            {
                var origRes = await GetEmailAsync(source, account!.Id, replyToUid.Value, replyFolder, fetchFromServerIfMissing: true, ct);
                if (origRes.Success && origRes.Data != null)
                {
                    var orig = origRes.Data;
                    isReply = true;
                    if (string.IsNullOrWhiteSpace(finalTo)) finalTo = orig.Sender;
                    if (string.IsNullOrWhiteSpace(finalSubject))
                    {
                        finalSubject = orig.Subject.StartsWith("Re:", StringComparison.OrdinalIgnoreCase)
                            ? orig.Subject
                            : $"Re: {orig.Subject}";
                    }
                    inReplyTo = orig.MessageId;
                    references.AddRange(orig.References);
                    if (!string.IsNullOrWhiteSpace(orig.MessageId) && !references.Contains(orig.MessageId))
                    {
                        references.Add(orig.MessageId);
                    }
                }
            }

            var draft = new MailDraft
            {
                Id = Guid.NewGuid().ToString("N"),
                AccountId = account!.Id,
                AccountName = account.Name,
                AccountEmail = account.Email,
                Origin = DraftOrigin.Agent,
                CreatedBy = source == "mcp" ? "kmail-mcp" : "kmail-cli",
                To = finalTo,
                Cc = cc ?? string.Empty,
                Bcc = bcc ?? string.Empty,
                Subject = finalSubject,
                BodyMarkdown = bodyMarkdown ?? string.Empty,
                InReplyTo = inReplyTo,
                References = references,
                IsReply = isReply,
                SendAsPlaintextOnly = sendAsPlaintextOnly,
                SourceEmailUid = replyToUid,
                SourceEmailFolder = replyToUid.HasValue ? replyFolder : null
            };

            var (ok, _, saveMsg) = await _draftService.SaveDraftAsync(draft, account, syncToServerIfEnabled: true, null, ct);
            if (!ok)
            {
                _mailDb.LogAgentActivity(source, "create_draft", account.Email, "error", saveMsg);
                return AgentResult<MailDraft>.Fail(saveMsg);
            }

            _mailDb.LogAgentActivity(source, "create_draft", account.Email, "allowed", $"Created agent draft {draft.Id} ({saveMsg})");
            return AgentResult<MailDraft>.Ok(draft, saveMsg);
        }

        public async Task<AgentResult<MailDraft>> UpdateDraftAsync(
            string source,
            string draftId,
            string? to = null,
            string? cc = null,
            string? bcc = null,
            string? subject = null,
            string? bodyMarkdown = null,
            bool? sendAsPlaintextOnly = null,
            CancellationToken ct = default)
        {
            var settings = _agentSettingsService.Load();
            var enabledCheck = AgentPolicyService.CheckKmailEnabled(settings, _bypassEnableCheck);
            if (!enabledCheck.Allowed)
            {
                _mailDb.LogAgentActivity(source, "update_draft", null, "denied", enabledCheck.DenialReason!);
                return AgentResult<MailDraft>.Denied(enabledCheck.DenialReason!);
            }

            var existing = _draftService.GetDraft(draftId);
            var account = existing != null ? FindAccount(existing.AccountId) : null;
            var mutationCheck = AgentPolicyService.CheckDraftMutationAccess(settings, account, existing);
            if (!mutationCheck.Allowed)
            {
                _mailDb.LogAgentActivity(source, "update_draft", account?.Email, "denied", mutationCheck.DenialReason!);
                return AgentResult<MailDraft>.Denied(mutationCheck.DenialReason!);
            }

            if (to != null) existing!.To = to;
            if (cc != null) existing!.Cc = cc;
            if (bcc != null) existing!.Bcc = bcc;
            if (subject != null) existing!.Subject = subject;
            if (bodyMarkdown != null) existing!.BodyMarkdown = bodyMarkdown;
            if (sendAsPlaintextOnly.HasValue) existing!.SendAsPlaintextOnly = sendAsPlaintextOnly.Value;

            var (ok, _, saveMsg) = await _draftService.SaveDraftAsync(existing!, account!, syncToServerIfEnabled: true, null, ct);
            if (!ok)
            {
                _mailDb.LogAgentActivity(source, "update_draft", account!.Email, "error", saveMsg);
                return AgentResult<MailDraft>.Fail(saveMsg);
            }

            _mailDb.LogAgentActivity(source, "update_draft", account!.Email, "allowed", $"Updated agent draft {existing!.Id}");
            return AgentResult<MailDraft>.Ok(existing!, saveMsg);
        }

        public async Task<AgentResult<string>> DeleteDraftAsync(
            string source,
            string draftId,
            CancellationToken ct = default)
        {
            var settings = _agentSettingsService.Load();
            var enabledCheck = AgentPolicyService.CheckKmailEnabled(settings, _bypassEnableCheck);
            if (!enabledCheck.Allowed)
            {
                _mailDb.LogAgentActivity(source, "delete_draft", null, "denied", enabledCheck.DenialReason!);
                return AgentResult<string>.Denied(enabledCheck.DenialReason!);
            }

            var existing = _draftService.GetDraft(draftId);
            var account = existing != null ? FindAccount(existing.AccountId) : null;
            var mutationCheck = AgentPolicyService.CheckDraftMutationAccess(settings, account, existing);
            if (!mutationCheck.Allowed)
            {
                _mailDb.LogAgentActivity(source, "delete_draft", account?.Email, "denied", mutationCheck.DenialReason!);
                return AgentResult<string>.Denied(mutationCheck.DenialReason!);
            }

            var (ok, msg) = await _draftService.DeleteDraftAsync(draftId, account, null, ct);
            if (!ok)
            {
                _mailDb.LogAgentActivity(source, "delete_draft", account?.Email, "error", msg);
                return AgentResult<string>.Fail(msg);
            }

            _mailDb.LogAgentActivity(source, "delete_draft", account?.Email, "allowed", $"Deleted agent draft {draftId}");
            return AgentResult<string>.Ok(draftId, msg);
        }

        public async Task<AgentResult<SendEmailResultDto>> SendEmailAsync(
            string source,
            string accountQuery,
            string? to = null,
            string? cc = null,
            string? bcc = null,
            string? subject = null,
            string? bodyMarkdown = null,
            uint? replyToUid = null,
            MailFolderType replyFolder = MailFolderType.Inbox,
            string? draftId = null,
            IReadOnlyList<string>? attachmentPaths = null,
            bool? sendAsPlaintextOnly = null,
            int waitSeconds = 30,
            CancellationToken ct = default)
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            _mailDb.ExpireStalePendingSendRequests(now);

            var settings = _agentSettingsService.Load();
            EmailAccount? account = FindAccount(accountQuery);
            string finalTo = to ?? string.Empty;
            string finalCc = cc ?? string.Empty;
            string finalBcc = bcc ?? string.Empty;
            string finalSubject = subject ?? string.Empty;
            string finalBody = bodyMarkdown ?? string.Empty;
            string? inReplyTo = null;
            var references = new List<string>();
            bool isReply = false;
            bool finalPlaintext = sendAsPlaintextOnly ?? false;
            IReadOnlyList<string>? finalAttachments = attachmentPaths;
            string? sourceDraftId = null;

            if (!string.IsNullOrWhiteSpace(draftId))
            {
                var existingDraft = _draftService.GetDraft(draftId);
                var draftAcc = existingDraft != null ? FindAccount(existingDraft.AccountId) : account;
                var mutCheck = AgentPolicyService.CheckDraftMutationAccess(settings, draftAcc, existingDraft);
                if (!mutCheck.Allowed)
                {
                    _mailDb.LogAgentActivity(source, "send_email", draftAcc?.Email ?? accountQuery, "denied", mutCheck.DenialReason!);
                    return AgentResult<SendEmailResultDto>.Denied(mutCheck.DenialReason!);
                }

                account ??= draftAcc;
                sourceDraftId = existingDraft!.Id;
                if (string.IsNullOrWhiteSpace(finalTo)) finalTo = existingDraft.To;
                if (string.IsNullOrWhiteSpace(finalCc)) finalCc = existingDraft.Cc;
                if (string.IsNullOrWhiteSpace(finalBcc)) finalBcc = existingDraft.Bcc;
                if (string.IsNullOrWhiteSpace(finalSubject)) finalSubject = existingDraft.Subject;
                if (string.IsNullOrWhiteSpace(finalBody)) finalBody = existingDraft.BodyMarkdown;
                inReplyTo = existingDraft.InReplyTo;
                references = existingDraft.References != null ? new List<string>(existingDraft.References) : new List<string>();
                isReply = existingDraft.IsReply;
                if (!sendAsPlaintextOnly.HasValue) finalPlaintext = existingDraft.SendAsPlaintextOnly;
                if ((finalAttachments == null || finalAttachments.Count == 0) &&
                    existingDraft.AttachmentPaths != null && existingDraft.AttachmentPaths.Count > 0)
                {
                    finalAttachments = existingDraft.AttachmentPaths;
                }
            }

            if (account != null && replyToUid.HasValue && replyToUid.Value > 0)
            {
                var origRes = await GetEmailAsync(source, account.Id, replyToUid.Value, replyFolder, fetchFromServerIfMissing: true, ct);
                if (origRes.Success && origRes.Data != null)
                {
                    var orig = origRes.Data;
                    isReply = true;
                    if (string.IsNullOrWhiteSpace(finalTo)) finalTo = orig.Sender;
                    if (string.IsNullOrWhiteSpace(finalSubject))
                    {
                        finalSubject = orig.Subject.StartsWith("Re:", StringComparison.OrdinalIgnoreCase)
                            ? orig.Subject
                            : $"Re: {orig.Subject}";
                    }
                    inReplyTo = orig.MessageId;
                    references.AddRange(orig.References);
                    if (!string.IsNullOrWhiteSpace(orig.MessageId) && !references.Contains(orig.MessageId))
                    {
                        references.Add(orig.MessageId);
                    }
                }
            }

            int sentLastHour = _mailDb.CountSentRequestsSince(now.AddHours(-1));
            int pendingCount = _mailDb.CountPendingSendRequests();
            DateTimeOffset? pausedUntil = _mailDb.GetAgentSendPausedUntilUtc();

            var eval = AgentPolicyService.EvaluateSendRequest(
                settings,
                account,
                finalTo,
                finalCc,
                finalBcc,
                finalAttachments,
                sentLastHour,
                pendingCount,
                pausedUntil,
                now,
                _bypassEnableCheck);

            if (eval.Disposition == SendDisposition.Denied)
            {
                _mailDb.LogAgentActivity(source, "send_email", account?.Email ?? accountQuery, "denied", eval.Reason!);
                return AgentResult<SendEmailResultDto>.Denied(eval.Reason!);
            }

            var req = new AgentSendRequest
            {
                Id = Guid.NewGuid().ToString("N"),
                AccountId = account!.Id,
                AccountName = account.Name,
                AccountEmail = account.Email,
                Source = source,
                To = finalTo,
                Cc = finalCc,
                Bcc = finalBcc,
                Subject = finalSubject,
                BodyMarkdown = finalBody,
                InReplyTo = inReplyTo,
                References = references,
                IsReply = isReply,
                SendAsPlaintextOnly = finalPlaintext,
                Attachments = eval.Attachments,
                RequiresExternalAttachmentApproval = eval.RequiresExternalAttachmentApproval,
                RecipientCount = eval.ParsedRecipients.Count,
                SourceDraftId = sourceDraftId,
                CreatedUtc = now,
                ExpiresUtc = now.AddMinutes(2)
            };

            // Path A: Silent Trusted Auto-Send
            if (eval.Disposition == SendDisposition.AllowSilentAutoSend)
            {
                req.Status = SendRequestStatus.ApprovedSending;
                _mailDb.InsertSendRequest(req);

                var smtpDraft = BuildSendMailDraft(account, req);
                var appSettings = _configService.LoadConfig();
                var (ok, sendMsg) = await _smtpService.SendEmailAsync(smtpDraft, appSettings.SaveSentEmailsToImap, null, ct);
                if (ok)
                {
                    _mailDb.UpdateSendRequestResolution(req.Id, SendRequestStatus.AutoSent, sendMsg, sourceDraftId);
                    if (!string.IsNullOrWhiteSpace(sourceDraftId))
                    {
                        try { await _draftService.DeleteDraftAsync(sourceDraftId, account, null, ct); } catch { }
                    }
                    MailDatabaseService.SignalExternalChange();
                    _mailDb.LogAgentActivity(source, "auto_send", account.Email, "allowed", $"Auto-sent to {req.To} ('{req.Subject}')");
                    var updated = _mailDb.GetSendRequest(req.Id) ?? req;
                    return AgentResult<SendEmailResultDto>.Ok(ToSendResultDto(updated, sendMsg), sendMsg);
                }

                _mailDb.UpdateSendRequestResolution(req.Id, SendRequestStatus.Failed, sendMsg);
                _mailDb.LogAgentActivity(source, "auto_send", account.Email, "error", sendMsg);
                return AgentResult<SendEmailResultDto>.Fail(sendMsg);
            }

            // Path B: Desktop User Approval Required
            if (WorkstationLockDetector.IsWorkstationLocked())
            {
                var draft = MailDatabaseService.BuildAgentDraftFromSendRequest(req, "kmail-locked");
                await _draftService.SaveDraftAsync(draft, account, syncToServerIfEnabled: false, null, ct);

                req.Status = SendRequestStatus.RejectedLocked;
                req.ResolvedUtc = now;
                req.SavedDraftId = draft.Id;
                req.ResultMessage = "Workstation is locked; send auto-rejected and saved as an agent draft.";
                _mailDb.InsertSendRequest(req);
                MailDatabaseService.SignalExternalChange();
                _mailDb.LogAgentActivity(source, "send_email", account.Email, "denied", $"Workstation locked; saved draft {draft.Id}");
                return AgentResult<SendEmailResultDto>.DeniedWithData(req.ResultMessage, ToSendResultDto(req));
            }

            req.Status = SendRequestStatus.PendingApproval;
            _mailDb.InsertSendRequest(req);
            _mailDb.LogAgentActivity(source, "send_request", account.Email, "allowed", $"Queued approval request {req.Id} -> {req.To}");

            if (!TryLaunchApprovalHost(req.Id, out string? launchError))
            {
                var fallbackDraft = MailDatabaseService.BuildAgentDraftFromSendRequest(req, "kmail-host-error");
                await _draftService.SaveDraftAsync(fallbackDraft, account, syncToServerIfEnabled: false, null, ct);
                string errMsg = launchError ?? "Could not launch KerkenezMail desktop approval UI. Open Kerkenez Mail once so its executable path is registered.";
                _mailDb.UpdateSendRequestResolution(req.Id, SendRequestStatus.Failed, errMsg, fallbackDraft.Id);
                _mailDb.LogAgentActivity(source, "send_email", account.Email, "error", errMsg);
                return AgentResult<SendEmailResultDto>.Fail(errMsg);
            }

            int clampedWait = Math.Clamp(waitSeconds, 0, 45);
            if (clampedWait > 0)
            {
                await WaitForSendResolutionAsync(req.Id, TimeSpan.FromSeconds(clampedWait), ct);
            }

            _mailDb.ExpireStalePendingSendRequests(DateTimeOffset.UtcNow);
            var current = _mailDb.GetSendRequest(req.Id) ?? req;
            return MapSendOutcomeToAgentResult(current);
        }

        public AgentResult<SendEmailResultDto> GetSendStatus(string source, string requestId)
        {
            var settings = _agentSettingsService.Load();
            var enabledCheck = AgentPolicyService.CheckKmailEnabled(settings, _bypassEnableCheck);
            if (!enabledCheck.Allowed)
            {
                _mailDb.LogAgentActivity(source, "get_send_status", null, "denied", enabledCheck.DenialReason!);
                return AgentResult<SendEmailResultDto>.Denied(enabledCheck.DenialReason!);
            }

            _mailDb.ExpireStalePendingSendRequests(DateTimeOffset.UtcNow);
            var req = _mailDb.GetSendRequest(requestId);
            if (req == null)
            {
                return AgentResult<SendEmailResultDto>.Fail($"Send request '{requestId}' was not found.");
            }

            var account = FindAccount(req.AccountId);
            var access = AgentPolicyService.CheckAccountReadAccess(settings, account);
            if (!access.Allowed)
            {
                _mailDb.LogAgentActivity(source, "get_send_status", account?.Email, "denied", access.DenialReason!);
                return AgentResult<SendEmailResultDto>.Denied(access.DenialReason!);
            }

            _mailDb.LogAgentActivity(source, "get_send_status", account?.Email, "allowed", $"Status for {req.Id}: {req.Status}");
            var dto = ToSendResultDto(req);
            return AgentResult<SendEmailResultDto>.Ok(dto, dto.Message);
        }

        private async Task WaitForSendResolutionAsync(string requestId, TimeSpan timeout, CancellationToken ct)
        {
            DateTimeOffset deadline = DateTimeOffset.UtcNow.Add(timeout);
            using var doneEvt = new EventWaitHandle(false, EventResetMode.ManualReset, MailDatabaseService.SendDoneEventName(requestId));

            while (DateTimeOffset.UtcNow < deadline && !ct.IsCancellationRequested)
            {
                var current = _mailDb.GetSendRequest(requestId);
                if (current == null || current.Status != SendRequestStatus.PendingApproval)
                {
                    return;
                }

                if (doneEvt.WaitOne(350))
                {
                    return;
                }

                try
                {
                    await Task.Delay(50, ct);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }

        private bool TryLaunchApprovalHost(string requestId, out string? error)
        {
            error = null;
            if (LaunchApprovalHostOverride != null)
            {
                bool ok = LaunchApprovalHostOverride(requestId);
                if (!ok) error = "Approval host launch rejected by test override.";
                return ok;
            }

            try
            {
                // Wake an already-running approval host if present
                try
                {
                    if (EventWaitHandle.TryOpenExisting(@"Local\KerkenezMail_SendApproval_WakeEvent", out var wakeEvt))
                    {
                        using (wakeEvt) { wakeEvt.Set(); }
                    }
                }
                catch { }

                if (Mutex.TryOpenExisting(@"Local\KerkenezMail_SendApprovalHost_Mutex", out var existingMutex))
                {
                    existingMutex?.Dispose();
                    return true;
                }

                string? exePath = ResolveDesktopExePath();
                if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
                {
                    error = "KerkenezMail.exe path is not registered yet. Launch Kerkenez Mail once to register it.";
                    return false;
                }

                var proc = Process.Start(new ProcessStartInfo
                {
                    FileName = exePath,
                    Arguments = "--approve-send",
                    UseShellExecute = false,
                    CreateNoWindow = false
                });
                return proc != null;
            }
            catch (Exception ex)
            {
                error = $"Failed to launch desktop approval UI: {ex.Message}";
                return false;
            }
        }

        private string? ResolveDesktopExePath()
        {
            string? envExe = Environment.GetEnvironmentVariable("KERKENEZ_MAIL_APP_EXE");
            if (!string.IsNullOrWhiteSpace(envExe) && File.Exists(envExe)) return envExe;

            string? dbExe = _mailDb.GetDbMeta("app_exe_path");
            if (!string.IsNullOrWhiteSpace(dbExe) && File.Exists(dbExe)) return dbExe;

            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\KerkenezMail", false);
                string? installDir = key?.GetValue("InstallLocation") as string;
                if (!string.IsNullOrWhiteSpace(installDir))
                {
                    string candidate = Path.Combine(installDir, "KerkenezMail.exe");
                    if (File.Exists(candidate)) return candidate;
                }
            }
            catch { }

            string sibling = Path.Combine(AppContext.BaseDirectory, "KerkenezMail.exe");
            return File.Exists(sibling) ? sibling : null;
        }

        public static SendMailDraft BuildSendMailDraft(EmailAccount account, AgentSendRequest req)
        {
            var draft = new SendMailDraft
            {
                FromAccount = account,
                To = req.To,
                Cc = req.Cc,
                Bcc = req.Bcc,
                Subject = req.Subject,
                BodyMarkdown = req.BodyMarkdown,
                InReplyTo = req.InReplyTo,
                References = req.References != null ? new List<string>(req.References) : new List<string>(),
                IsReply = req.IsReply,
                SendAsPlaintextOnly = req.SendAsPlaintextOnly
            };

            if (req.Attachments != null)
            {
                foreach (var att in req.Attachments)
                {
                    if (!string.IsNullOrWhiteSpace(att.FilePath) && File.Exists(att.FilePath))
                    {
                        draft.Attachments.Add(AttachmentItem.FromFile(att.FilePath));
                    }
                }
            }

            return draft;
        }

        private static AgentResult<SendEmailResultDto> MapSendOutcomeToAgentResult(AgentSendRequest req)
        {
            var dto = ToSendResultDto(req);
            return req.Status switch
            {
                SendRequestStatus.Sent or SendRequestStatus.AutoSent or SendRequestStatus.PendingApproval or SendRequestStatus.OpenedAsDraft or SendRequestStatus.ApprovedSending
                    => AgentResult<SendEmailResultDto>.Ok(dto, dto.Message),
                SendRequestStatus.Rejected or SendRequestStatus.RejectedLocked or SendRequestStatus.TimedOut
                    => AgentResult<SendEmailResultDto>.DeniedWithData(dto.Message, dto),
                _ => AgentResult<SendEmailResultDto>.Fail(dto.Message)
            };
        }

        private static SendEmailResultDto ToSendResultDto(AgentSendRequest req, string? overrideMsg = null)
        {
            string statusStr = req.Status switch
            {
                SendRequestStatus.PendingApproval => "pending_approval",
                SendRequestStatus.ApprovedSending => "approved_sending",
                SendRequestStatus.Sent => "sent",
                SendRequestStatus.AutoSent => "auto_sent",
                SendRequestStatus.Rejected => "rejected",
                SendRequestStatus.OpenedAsDraft => "opened_as_draft",
                SendRequestStatus.TimedOut => "timed_out",
                SendRequestStatus.RejectedLocked => "rejected_locked",
                SendRequestStatus.Failed => "failed",
                _ => "unknown"
            };

            string msg = overrideMsg ?? req.ResultMessage ?? statusStr switch
            {
                "pending_approval" => "Waiting for user approval on desktop notification; poll get_send_status with request_id.",
                "sent" => "Email sent after desktop user approval.",
                "auto_sent" => "Email sent automatically under Trusted Auto-Send guardrails.",
                "opened_as_draft" => "User chose 'Edit in Kerkenez Mail'; saved as draft.",
                "rejected" => "Send request rejected by user.",
                "timed_out" => "Approval timed out; saved as an agent draft.",
                "rejected_locked" => "Workstation locked; auto-rejected and saved as an agent draft.",
                _ => "Send request failed."
            };

            return new SendEmailResultDto
            {
                RequestId = req.Id,
                Status = statusStr,
                Message = msg,
                SavedDraftId = req.SavedDraftId,
                ExpiresUtc = req.ExpiresUtc,
                ResolvedUtc = req.ResolvedUtc,
                RequiresExternalAttachmentApproval = req.RequiresExternalAttachmentApproval
            };
        }

        private EmailAccount? FindAccount(string? accountQuery)
        {
            if (string.IsNullOrWhiteSpace(accountQuery)) return null;
            var accounts = _configService.GetAccounts();
            string q = accountQuery.Trim();
            return accounts.FirstOrDefault(a =>
                string.Equals(a.Id, q, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(a.Email, q, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(a.Name, q, StringComparison.OrdinalIgnoreCase));
        }

        private List<EmailAccount> ResolveAuthorizedAccounts(
            AgentSettings settings,
            string? accountQuery,
            out string? error,
            out bool denied)
        {
            error = null;
            denied = false;

            if (!string.IsNullOrWhiteSpace(accountQuery))
            {
                var acc = FindAccount(accountQuery);
                var access = AgentPolicyService.CheckAccountReadAccess(settings, acc);
                if (!access.Allowed)
                {
                    error = access.DenialReason;
                    denied = true;
                    return new List<EmailAccount>();
                }
                return new List<EmailAccount> { acc! };
            }

            var authorized = _configService.GetAccounts()
                .Where(a => AgentPolicyService.CheckAccountReadAccess(settings, a).Allowed)
                .ToList();

            if (authorized.Count == 0)
            {
                error = "No enabled accounts with agent read access are available.";
                denied = false;
            }

            return authorized;
        }

        private static EmailHeaderDto ToHeaderDto(EmailItem e) => new EmailHeaderDto
        {
            AccountId = e.AccountId,
            AccountEmail = e.AccountEmail,
            Folder = e.Folder.ToString(),
            Uid = e.UniqueId,
            Subject = e.Subject,
            Sender = e.Sender,
            Date = e.Date,
            IsRead = e.IsRead,
            IsArchived = e.IsArchived,
            Priority = e.Priority,
            Summary = e.Summary ?? string.Empty,
            HasAttachments = e.HasAttachments,
            AttachmentCount = e.Attachments?.Count ?? 0,
            MessageId = e.MessageId
        };
    }
}
