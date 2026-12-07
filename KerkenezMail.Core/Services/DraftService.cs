using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using KerkenezMail.Models;

namespace KerkenezMail.Services
{
    public sealed class DraftService
    {
        private readonly MailDatabaseService _mailDb;
        private readonly ImapService _imapService;
        private readonly AgentSettingsService _agentSettingsService;

        public DraftService(
            MailDatabaseService mailDb,
            ImapService imapService,
            AgentSettingsService agentSettingsService)
        {
            _mailDb = mailDb ?? throw new ArgumentNullException(nameof(mailDb));
            _imapService = imapService ?? throw new ArgumentNullException(nameof(imapService));
            _agentSettingsService = agentSettingsService ?? throw new ArgumentNullException(nameof(agentSettingsService));
        }

        public async Task<List<MailDraft>> ListDraftsAsync(
            IReadOnlyList<EmailAccount> accounts,
            string? accountIdFilter = null,
            DraftOrigin? originFilter = null,
            bool includeServerDrafts = false,
            IProgress<string>? logger = null,
            CancellationToken ct = default)
        {
            var localDrafts = (originFilter == DraftOrigin.Server)
                ? new List<MailDraft>()
                : _mailDb.ListDrafts(accountIdFilter, originFilter);

            if (!includeServerDrafts || (originFilter.HasValue && originFilter.Value != DraftOrigin.Server))
            {
                return localDrafts.OrderByDescending(d => d.UpdatedUtc).ToList();
            }

            var syncedServerKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var ld in _mailDb.ListDrafts(accountIdFilter, null))
            {
                if (ld.IsSyncedToServer && ld.ServerUid.HasValue)
                {
                    syncedServerKeys.Add($"{ld.AccountId}:{ld.ServerUid.Value}");
                }
            }

            var targetAccounts = (accounts ?? Array.Empty<EmailAccount>())
                .Where(a => a.IsEnabled && (string.IsNullOrWhiteSpace(accountIdFilter) ||
                    string.Equals(a.Id, accountIdFilter, StringComparison.OrdinalIgnoreCase)))
                .ToList();

            if (targetAccounts.Count > 0)
            {
                var tasks = targetAccounts.Select(async acc =>
                {
                    try
                    {
                        return await _imapService.ListServerDraftsAsync(acc, 50, logger, ct);
                    }
                    catch
                    {
                        return new List<MailDraft>();
                    }
                });

                var serverBatches = await Task.WhenAll(tasks);
                foreach (var batch in serverBatches)
                {
                    foreach (var sd in batch)
                    {
                        if (sd.ServerUid.HasValue && syncedServerKeys.Contains($"{sd.AccountId}:{sd.ServerUid.Value}"))
                        {
                            continue;
                        }
                        localDrafts.Add(sd);
                    }
                }
            }

            return localDrafts.OrderByDescending(d => d.UpdatedUtc).ToList();
        }

        public MailDraft? GetDraft(string draftId)
        {
            return _mailDb.GetDraft(draftId);
        }

        public async Task<(bool Success, bool SyncedToServer, string Message)> SaveDraftAsync(
            MailDraft draft,
            EmailAccount account,
            bool syncToServerIfEnabled,
            IProgress<string>? logger = null,
            CancellationToken ct = default)
        {
            if (draft == null) throw new ArgumentNullException(nameof(draft));
            if (account == null) throw new ArgumentNullException(nameof(account));

            draft.AccountId = account.Id;
            draft.AccountName = account.Name;
            draft.AccountEmail = account.Email;
            if (string.IsNullOrWhiteSpace(draft.Id)) draft.Id = Guid.NewGuid().ToString("N");
            if (draft.CreatedUtc == default) draft.CreatedUtc = DateTimeOffset.UtcNow;
            draft.UpdatedUtc = DateTimeOffset.UtcNow;

            bool syncedNow = false;
            string note = "Saved locally.";

            if (syncToServerIfEnabled && account.IsEnabled)
            {
                var agentSettings = _agentSettingsService.Load();
                if (agentSettings.SyncDraftsToImap)
                {
                    var (ok, newUid, uidVal, serverMsg) = await _imapService.SaveServerDraftAsync(account, draft, logger, ct);
                    if (ok)
                    {
                        draft.IsSyncedToServer = true;
                        draft.ServerUid = newUid;
                        draft.ServerUidValidity = uidVal;
                        syncedNow = true;
                        note = "Saved locally and synced to server Drafts folder.";
                    }
                    else
                    {
                        note = $"Saved locally (server sync skipped: {serverMsg}).";
                    }
                }
            }

            _mailDb.UpsertDraft(draft);
            MailDatabaseService.SignalExternalChange();
            return (true, syncedNow, note);
        }

        public async Task<(bool Success, string Message)> DeleteDraftAsync(
            string draftId,
            EmailAccount? account,
            IProgress<string>? logger = null,
            CancellationToken ct = default)
        {
            var existing = _mailDb.GetDraft(draftId);
            if (existing == null)
            {
                return (false, "Draft not found.");
            }

            bool deleted = _mailDb.DeleteDraft(draftId);
            if (!deleted)
            {
                return (false, "Draft could not be deleted.");
            }

            if (existing.IsSyncedToServer && existing.ServerUid.HasValue && account != null && account.IsEnabled)
            {
                try
                {
                    await _imapService.DeleteServerDraftAsync(account, existing.ServerUid.Value, logger, ct);
                }
                catch { }
            }

            MailDatabaseService.SignalExternalChange();
            return (true, "Draft deleted.");
        }

        public async Task<(bool Success, string Message)> DeleteServerOnlyDraftAsync(
            EmailAccount account,
            uint serverUid,
            IProgress<string>? logger = null,
            CancellationToken ct = default)
        {
            if (account == null || serverUid == 0) return (false, "Invalid server draft.");
            return await _imapService.DeleteServerDraftAsync(account, serverUid, logger, ct);
        }
    }
}
