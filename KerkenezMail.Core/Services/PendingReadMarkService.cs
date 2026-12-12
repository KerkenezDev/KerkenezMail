using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using KerkenezMail.Models;

namespace KerkenezMail.Services
{
    /// <summary>
    /// Drains queued read/unread status changes from the persistent pending_read_marks table to IMAP servers.
    /// Shared by both the UI (startup/debounce/shutdown) and background Tray Daemon so queued marks survive app exit.
    /// </summary>
    public static class PendingReadMarkService
    {
        public static async Task<int> FlushPendingReadMarksAsync(
            ConfigService configService,
            MailDatabaseService mailDb,
            ImapService imapService,
            IProgress<string>? logger = null,
            CancellationToken ct = default)
        {
            if (configService == null || mailDb == null || imapService == null) return 0;

            var pending = mailDb.GetPendingReadMarks();
            if (pending.Count == 0) return 0;

            var accountsById = configService.GetAccounts()
                .ToDictionary(a => a.Id, StringComparer.OrdinalIgnoreCase);

            int flushedCount = 0;

            foreach (var group in pending.GroupBy(p => (p.AccountId, p.Folder, p.TargetIsRead)))
            {
                if (ct.IsCancellationRequested) break;

                var uids = group.Select(x => x.Uid).Where(u => u > 0).Distinct().ToList();
                if (uids.Count == 0) continue;

                if (!accountsById.TryGetValue(group.Key.AccountId, out var account) || !account.IsEnabled)
                {
                    mailDb.RemovePendingReadMarks(group.Key.AccountId, group.Key.Folder, uids);
                    continue;
                }

                var (ok, msg) = await imapService.SetReadStatusAsync(
                    account,
                    uids,
                    group.Key.Folder,
                    group.Key.TargetIsRead,
                    logger,
                    ct).ConfigureAwait(false);

                if (ok)
                {
                    mailDb.RemovePendingReadMarks(group.Key.AccountId, group.Key.Folder, uids);
                    mailDb.UpdateEmailReadStatus(group.Key.AccountId, group.Key.Folder, uids, group.Key.TargetIsRead);
                    flushedCount += uids.Count;
                    logger?.Report($"[✓] {account.Name}: Synced {uids.Count} read-status update(s) to IMAP.");
                }
                else
                {
                    mailDb.IncrementPendingReadMarkAttempts(group.Key.AccountId, group.Key.Folder, uids, maxAttempts: 5);
                    logger?.Report($"[!] {account.Name}: Deferred read-status sync ({msg}).");
                }
            }

            if (flushedCount > 0)
            {
                MailDatabaseService.SignalTrayUnreadSync();
            }

            return flushedCount;
        }
    }
}
