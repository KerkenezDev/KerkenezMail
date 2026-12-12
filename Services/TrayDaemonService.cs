using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Search;
using MailKit.Security;
using KerkenezMail.Models;

namespace KerkenezMail.Services
{
    public class UnreadNotificationInfo
    {
        public string AccountName { get; set; } = "";
        public string Sender { get; set; } = "";
        public string Subject { get; set; } = "";
        public DateTimeOffset Date { get; set; }
    }

    public class TrayDaemonService : IDisposable
    {
        private readonly ConfigService _configService;
        private readonly MailDatabaseService _mailDb;
        private readonly ImapService _imapService = new ImapService();
        private readonly HashSet<string> _seenUnreadUids = new HashSet<string>();
        private readonly SemaphoreSlim _checkLock = new SemaphoreSlim(1, 1);
        private System.Threading.Timer? _pollTimer;
        private CancellationTokenSource? _cts;
        private DateTime _lastMaintenanceUtc = DateTime.MinValue;
        private bool _isDisposed;

        public event Action<int, string>? UnreadStatusUpdated;
        public event Action<List<UnreadNotificationInfo>>? NewUnreadEmailsDiscovered;

        public int CurrentUnreadCount { get; private set; } = 0;
        public bool IsChecking { get; private set; }

        public TrayDaemonService(ConfigService? configService = null, MailDatabaseService? mailDb = null)
        {
            _configService = configService ?? new ConfigService();
            _mailDb = mailDb ?? new MailDatabaseService(
                ConfigService.MailDatabaseFilePath,
                new MailDbKeyVaultService(ConfigService.MailDbKeyFilePath),
                isDaemonMode: true);
        }

        public void Start()
        {
            if (_isDisposed) return;

            _cts = new CancellationTokenSource();
            ScheduleNextPoll(TimeSpan.FromSeconds(2)); // Initial check shortly after startup
        }

        public void Stop()
        {
            _cts?.Cancel();
            _pollTimer?.Dispose();
            _pollTimer = null;
        }

        public void RestartWithNewInterval()
        {
            Stop();
            Start();
        }

        private void ScheduleNextPoll(TimeSpan delay)
        {
            if (_isDisposed) return;

            _pollTimer?.Dispose();
            _pollTimer = new System.Threading.Timer(async _ =>
            {
                await RunCheckAsync();
                
                // Reload config to get dynamic interval updates
                _configService.LoadConfig();
                int minutes = Math.Max(1, _configService.Settings.TrayRefreshIntervalMinutes);
                ScheduleNextPoll(TimeSpan.FromMinutes(minutes));
            }, null, (int)delay.TotalMilliseconds, Timeout.Infinite);
        }

        public async Task TriggerCheckNowAsync()
        {
            await RunCheckAsync();
        }

        public async Task SyncPendingAndRefreshUnreadBadgeFromDbAsync()
        {
            await _checkLock.WaitAsync();
            try
            {
                _configService.LoadConfig();
                var settings = _configService.Settings;
                var accounts = _configService.GetAccounts().Where(a => a.IsEnabled).ToList();

                if (_mailDb.HasPendingReadMarks())
                {
                    await PendingReadMarkService.FlushPendingReadMarksAsync(
                        _configService,
                        _mailDb,
                        _imapService,
                        null,
                        _cts?.Token ?? CancellationToken.None);
                }

                if (accounts.Count == 0)
                {
                    CurrentUnreadCount = 0;
                    _seenUnreadUids.Clear();
                    UnreadStatusUpdated?.Invoke(0, "No accounts configured or enabled");
                    return;
                }

                int totalUnread;
                if (settings.EnableMailDatabase)
                {
                    totalUnread = _mailDb.GetTotalUnreadInboxCount(accounts.Select(a => a.Id));
                }
                else
                {
                    var ct = _cts?.Token ?? CancellationToken.None;
                    var counts = await Task.WhenAll(accounts.Select(acc => QueryUnreadCountQuietAsync(acc, ct)));
                    totalUnread = counts.Sum();
                }

                CurrentUnreadCount = totalUnread;
                if (totalUnread == 0)
                {
                    _seenUnreadUids.Clear();
                }

                string status = totalUnread == 0
                    ? "All caught up (0 unread)"
                    : $"{totalUnread} unread email{(totalUnread > 1 ? "s" : "")}";

                // Quietly refresh tray icon and tooltip without raising toast notifications
                UnreadStatusUpdated?.Invoke(totalUnread, status);
            }
            catch
            {
                // Best-effort quiet badge refresh
            }
            finally
            {
                _checkLock.Release();
                MailDatabaseService.ReleaseNativePools();
                NativeMethods.TrimWorkingSet();
            }
        }

        private async Task<int> QueryUnreadCountQuietAsync(EmailAccount account, CancellationToken ct)
        {
            using var client = new ImapClient();
            try
            {
                client.Timeout = 10000;
                var sslOption = account.UseSsl ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.Auto;
                await client.ConnectAsync(account.Host, account.Port, sslOption, ct);
                await OutlookOAuthService.AuthenticateMailServiceAsync(client, account, _configService, ct: ct);

                var inbox = client.Inbox;
                await inbox.OpenAsync(FolderAccess.ReadOnly, ct);
                var unreadUids = await inbox.SearchAsync(SearchQuery.NotSeen, ct);
                int count = unreadUids.Count;
                await client.DisconnectAsync(true, ct);
                return count;
            }
            catch
            {
                return 0;
            }
        }

        public async Task RunCheckAsync()
        {
            if (!await _checkLock.WaitAsync(0)) return; // Prevent concurrent overlap

            try
            {
                IsChecking = true;
                _configService.LoadConfig();
                var settings = _configService.Settings;
                var accounts = _configService.GetAccounts().Where(a => a.IsEnabled).ToList();

                if (_mailDb.HasPendingReadMarks())
                {
                    await PendingReadMarkService.FlushPendingReadMarksAsync(
                        _configService,
                        _mailDb,
                        _imapService,
                        null,
                        _cts?.Token ?? CancellationToken.None);
                }

                if (accounts.Count == 0)
                {
                    CurrentUnreadCount = 0;
                    UnreadStatusUpdated?.Invoke(0, "No accounts configured or enabled");
                    return;
                }

                int totalUnread = 0;
                var newNotifications = new List<UnreadNotificationInfo>();
                var currentCycleSeenUids = new HashSet<string>();

                var checkTasks = accounts.Select(async account =>
                {
                    return await CheckAccountUnreadAsync(account, settings, _cts?.Token ?? CancellationToken.None);
                });

                var results = await Task.WhenAll(checkTasks);
                bool anyWroteToDb = false;

                foreach (var res in results)
                {
                    totalUnread += res.UnreadCount;
                    foreach (var uidKey in res.FoundUids)
                    {
                        currentCycleSeenUids.Add(uidKey);
                    }
                    newNotifications.AddRange(res.NewNotifications);
                    if (res.WroteToDb) anyWroteToDb = true;
                }

                // Clean up stale UIDs from tracker that are no longer unread
                _seenUnreadUids.RemoveWhere(uid => !currentCycleSeenUids.Contains(uid));

                if (settings.EnableMailDatabase)
                {
                    if (anyWroteToDb)
                    {
                        MailDatabaseService.SignalExternalChange();
                    }

                    if ((DateTime.UtcNow - _lastMaintenanceUtc).TotalHours >= 6)
                    {
                        try
                        {
                            _mailDb.PruneByFolderRules(settings.GetAllFolderCacheRules(), removeDisabledFolders: true);
                            _mailDb.RotateEncryptionKey(
                                force: false,
                                rotationDays: settings.MailDbKeyRotationDays,
                                ct: _cts?.Token ?? CancellationToken.None);
                            _lastMaintenanceUtc = DateTime.UtcNow;
                        }
                        catch { }
                    }
                }

                CurrentUnreadCount = totalUnread;

                string status = totalUnread == 0
                    ? "All caught up (0 unread)"
                    : $"{totalUnread} unread email{(totalUnread > 1 ? "s" : "")}";

                UnreadStatusUpdated?.Invoke(totalUnread, status);

                if (settings.EnableTrayNotifications && newNotifications.Count > 0)
                {
                    NewUnreadEmailsDiscovered?.Invoke(newNotifications);
                }
            }
            catch (Exception ex)
            {
                UnreadStatusUpdated?.Invoke(CurrentUnreadCount, $"Check error: {ex.Message}");
            }
            finally
            {
                IsChecking = false;
                _checkLock.Release();

                // Release SQLite pools & compact memory to maintain sub-5MB idle footprint
                MailDatabaseService.ReleaseNativePools();
                NativeMethods.TrimWorkingSet();
            }
        }

        private async Task<(int UnreadCount, List<string> FoundUids, List<UnreadNotificationInfo> NewNotifications, bool WroteToDb)> CheckAccountUnreadAsync(
            EmailAccount account,
            AppSettings settings,
            CancellationToken ct)
        {
            var foundUids = new List<string>();
            var newNotifs = new List<UnreadNotificationInfo>();
            int unreadCount = 0;
            bool wroteToDb = false;

            using var client = new ImapClient();
            try
            {
                client.Timeout = 10000;
                var sslOption = account.UseSsl ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.Auto;

                await client.ConnectAsync(account.Host, account.Port, sslOption, ct);
                await OutlookOAuthService.AuthenticateMailServiceAsync(client, account, _configService, ct: ct);

                var inbox = client.Inbox;
                await inbox.OpenAsync(FolderAccess.ReadOnly, ct);

                uint uidValidity = inbox.UidValidity;
                var unreadUids = await inbox.SearchAsync(SearchQuery.NotSeen, ct);
                unreadCount = unreadUids.Count;

                bool cacheInboxInDb = settings.IsFolderDatabaseEnabled(MailFolderType.Inbox);
                int inboxRetentionDays = settings.GetFolderRetentionDays(MailFolderType.Inbox);

                if (cacheInboxInDb)
                {
                    var existingStates = _mailDb.GetFolderUidStates(account.Id, MailFolderType.Inbox);
                    var unreadDict = new Dictionary<uint, bool>(unreadUids.Count);
                    foreach (var uid in unreadUids)
                    {
                        unreadDict[uid.Id] = false; // false = unread
                    }

                    bool uidReset = _mailDb.SyncFolderFlagsAndDeletions(
                        account.Id,
                        MailFolderType.Inbox,
                        uidValidity,
                        allServerUids: null,
                        readFlagUpdates: unreadDict,
                        unreadCount: unreadCount,
                        markMissingUnreadAsRead: true);

                    if (uidReset)
                    {
                        existingStates.Clear();
                    }

                    var newlyDiscoveredUids = new HashSet<uint>();
                    foreach (var uid in unreadUids)
                    {
                        string uidKey = $"{account.Id}:{uid.Id}";
                        foundUids.Add(uidKey);

                        bool alreadyNotifiedInDb = existingStates.TryGetValue(uid.Id, out var st) && st.WasNotified;
                        if (!alreadyNotifiedInDb && !_seenUnreadUids.Contains(uidKey))
                        {
                            _seenUnreadUids.Add(uidKey);
                            newlyDiscoveredUids.Add(uid.Id);
                        }
                    }

                    // Stream up to 10 latest unread emails needing full body cache 1-by-1 and discard immediately
                    int cacheCap = Math.Min(Math.Max(1, settings.MaxEmailsPerAccount), 10);
                    var uidsToCache = unreadUids
                        .Reverse()
                        .Where(u => !existingStates.TryGetValue(u.Id, out var st) || !st.HasFullBody)
                        .Take(cacheCap)
                        .ToList();

                    var handledNotifs = new HashSet<uint>();
                    foreach (var uid in uidsToCache)
                    {
                        if (ct.IsCancellationRequested) break;
                        try
                        {
                            var emailItem = await ImapService.FetchEmailWithoutAttachmentsAsync(
                                inbox,
                                account,
                                uid,
                                uidValidity,
                                MailFolderType.Inbox,
                                isRead: false,
                                ct);
                            if (emailItem == null) continue;

                            bool isNewNotif = newlyDiscoveredUids.Contains(uid.Id);
                            var upsertRes = _mailDb.UpsertEmail(
                                emailItem,
                                inboxRetentionDays,
                                markNotified: isNewNotif || settings.EnableTrayNotifications,
                                preserveExistingSummary: true);

                            if (upsertRes.StoredCount > 0)
                            {
                                wroteToDb = true;
                            }

                            if (isNewNotif && settings.EnableTrayNotifications && newNotifs.Count < 5)
                            {
                                newNotifs.Add(new UnreadNotificationInfo
                                {
                                    AccountName = account.Name,
                                    Sender = emailItem.Sender,
                                    Subject = emailItem.Subject,
                                    Date = emailItem.Date
                                });
                            }

                            handledNotifs.Add(uid.Id);
                        }
                        catch
                        {
                            // Continue streaming remaining messages cleanly
                        }
                    }

                    // For any remaining newly discovered unread UIDs not streamed above, fetch lightweight Envelopes if needed
                    var remainingNewUids = newlyDiscoveredUids
                        .Where(id => !handledNotifs.Contains(id))
                        .ToList();

                    if (remainingNewUids.Count > 0)
                    {
                        if (settings.EnableTrayNotifications && newNotifs.Count < 5)
                        {
                            int slotsLeft = 5 - newNotifs.Count;
                            var envUids = remainingNewUids.Take(slotsLeft).Select(id => new UniqueId(id)).ToList();
                            var summaries = await inbox.FetchAsync(envUids, MessageSummaryItems.Envelope | MessageSummaryItems.UniqueId, ct);

                            foreach (var s in summaries)
                            {
                                string sender = s.Envelope?.From?.Mailboxes?.FirstOrDefault()?.ToString()
                                             ?? s.Envelope?.From?.ToString()
                                             ?? "(Unknown Sender)";
                                string subject = string.IsNullOrWhiteSpace(s.Envelope?.Subject)
                                             ? "(No Subject)"
                                             : s.Envelope.Subject;

                                newNotifs.Add(new UnreadNotificationInfo
                                {
                                    AccountName = account.Name,
                                    Sender = sender,
                                    Subject = subject,
                                    Date = s.Envelope?.Date ?? DateTimeOffset.Now
                                });
                            }
                        }

                        _mailDb.MarkUidsNotified(account.Id, MailFolderType.Inbox, remainingNewUids);
                    }
                }
                else
                {
                    var newUidsToFetch = new List<UniqueId>();

                    foreach (var uid in unreadUids)
                    {
                        string uidKey = $"{account.Id}:{uid.Id}";
                        foundUids.Add(uidKey);

                        if (!_seenUnreadUids.Contains(uidKey))
                        {
                            _seenUnreadUids.Add(uidKey);
                            if (settings.EnableTrayNotifications)
                            {
                                newUidsToFetch.Add(uid);
                            }
                        }
                    }

                    if (settings.EnableTrayNotifications && newUidsToFetch.Count > 0)
                    {
                        var targetUids = newUidsToFetch.Take(5).ToList();
                        var summaries = await inbox.FetchAsync(targetUids, MessageSummaryItems.Envelope | MessageSummaryItems.UniqueId, ct);

                        foreach (var s in summaries)
                        {
                            string sender = s.Envelope?.From?.Mailboxes?.FirstOrDefault()?.ToString()
                                         ?? s.Envelope?.From?.ToString()
                                         ?? "(Unknown Sender)";
                            string subject = string.IsNullOrWhiteSpace(s.Envelope?.Subject)
                                         ? "(No Subject)"
                                         : s.Envelope.Subject;

                            newNotifs.Add(new UnreadNotificationInfo
                            {
                                AccountName = account.Name,
                                Sender = sender,
                                Subject = subject,
                                Date = s.Envelope?.Date ?? DateTimeOffset.Now
                            });
                        }
                    }
                }

                await client.DisconnectAsync(true, ct);
            }
            catch
            {
                // Silently handle transient connection errors in daemon polling
            }

            return (unreadCount, foundUids, newNotifs, wroteToDb);
        }

        public void Dispose()
        {
            if (_isDisposed) return;
            _isDisposed = true;
            Stop();
            _checkLock.Dispose();
        }
    }
}
