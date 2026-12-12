using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Search;
using MailKit.Security;
using MimeKit;
using KerkenezMail.Models;

namespace KerkenezMail.Services
{
    public class ImapService
    {
        private static readonly string[] MailingListHeaderNames =
        {
            "List-Unsubscribe",
            "List-ID",
            "List-Post",
            "Feedback-ID",
            "X-Campaign",
            "X-Mailgun-Tag",
            "X-SES-Outgoing",
            "Precedence"
        };

        public static FetchRequest CreateNoAttachmentFetchRequest()
        {
            return new FetchRequest(
                MessageSummaryItems.UniqueId |
                MessageSummaryItems.Flags |
                MessageSummaryItems.Envelope |
                MessageSummaryItems.BodyStructure |
                MessageSummaryItems.References,
                MailingListHeaderNames);
        }

        public async Task<(bool Success, string Message, int UnreadCount)> TestConnectionAsync(
            EmailAccount account,
            CancellationToken ct = default)
        {
            using var client = new ImapClient();
            try
            {
                client.Timeout = 10000;
                var sslOption = account.UseSsl ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.Auto;

                await client.ConnectAsync(account.Host, account.Port, sslOption, ct);
                await AuthenticateClientAsync(client, account, ct: ct);

                var inbox = client.Inbox;
                await inbox.OpenAsync(FolderAccess.ReadOnly, ct);
                var unreadUids = await inbox.SearchAsync(SearchQuery.NotSeen, ct);

                await client.DisconnectAsync(true, ct);
                return (true, $"Success: {unreadUids.Count} unread email(s) found.", unreadUids.Count);
            }
            catch (Exception ex)
            {
                return (false, $"Connection Failed: {ex.Message}", 0);
            }
        }

        public async Task<List<EmailItem>> FetchEmailsFromAccountAsync(
            EmailAccount account,
            AppSettings settings,
            IProgress<string>? logger = null,
            Action<EmailItem>? onEmailFetched = null,
            CancellationToken ct = default,
            MailFolderType folderType = MailFolderType.Inbox)
        {
            var emails = new List<EmailItem>();
            if (!account.IsEnabled) return emails;

            using var client = new ImapClient();
            try
            {
                logger?.Report($"[*] Connecting to {account.Name} ({account.Email})...");
                client.Timeout = 15000;
                var sslOption = account.UseSsl ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.Auto;

                await client.ConnectAsync(account.Host, account.Port, sslOption, ct);
                await AuthenticateClientAsync(client, account, logger, ct);

                var targetFolder = await ResolveFolderAsync(client, folderType, ct);
                if (targetFolder == null)
                {
                    logger?.Report($"[-] {account.Name}: {folderType.GetDisplayName()} folder not found on server.");
                    await client.DisconnectAsync(true, ct);
                    return emails;
                }

                await targetFolder.OpenAsync(FolderAccess.ReadWrite, ct);

                // Fetch either unread or all messages (for non-Inbox folders, always fetch all messages)
                var searchQuery = (folderType == MailFolderType.Inbox && settings.OnlyUnread)
                    ? SearchQuery.NotSeen
                    : SearchQuery.All;

                var uids = await targetFolder.SearchAsync(searchQuery, ct);

                if (uids.Count == 0)
                {
                    logger?.Report($"[✓] {account.Name}: {folderType.GetDisplayName()} is empty.");
                    await client.DisconnectAsync(true, ct);
                    return emails;
                }

                // Take latest N messages (highest UIDs)
                var targetUids = uids.Reverse().Take(settings.MaxEmailsPerAccount).ToList();
                logger?.Report($"[*] {account.Name} ({folderType.GetDisplayName()}): Found {uids.Count} total messages. Fetching {targetUids.Count} recent emails (without attachments)...");

                // Batch fetch envelope, flags, and BODYSTRUCTURE (never downloads attachment payloads)
                var summaries = await targetFolder.FetchAsync(targetUids, CreateNoAttachmentFetchRequest(), ct);
                var summaryByUid = summaries.ToDictionary(s => s.UniqueId);

                bool markAsSeenOnFetch = settings.GetEffectiveReadSyncMode() == ReadStatusSyncMode.DuringFetch;
                var markedSeenUids = new HashSet<uint>();
                if (markAsSeenOnFetch && folderType == MailFolderType.Inbox)
                {
                    var unreadToMark = targetUids
                        .Where(u => summaryByUid.TryGetValue(u, out var s) && !(s.Flags.HasValue && s.Flags.Value.HasFlag(MessageFlags.Seen)))
                        .ToList();
                    if (unreadToMark.Count > 0)
                    {
                        await targetFolder.AddFlagsAsync(unreadToMark, MessageFlags.Seen, true, ct);
                        foreach (var u in unreadToMark)
                        {
                            markedSeenUids.Add(u.Id);
                        }
                    }
                }

                foreach (var uid in targetUids)
                {
                    if (ct.IsCancellationRequested) break;

                    try
                    {
                        if (!summaryByUid.TryGetValue(uid, out var summary)) continue;
                        bool isRead = (summary.Flags.HasValue && summary.Flags.Value.HasFlag(MessageFlags.Seen))
                            || markedSeenUids.Contains(uid.Id);

                        var emailItem = await FetchEmailWithoutAttachmentsAsync(
                            targetFolder,
                            account,
                            summary,
                            targetFolder.UidValidity,
                            folderType,
                            isRead,
                            ct);

                        emails.Add(emailItem);

                        // Stream immediately to UI in real-time!
                        onEmailFetched?.Invoke(emailItem);
                    }
                    catch (Exception ex)
                    {
                        logger?.Report($"[!] Failed to load message UID {uid}: {ex.Message}");
                    }
                }

                await client.DisconnectAsync(true, ct);
                if (markedSeenUids.Count > 0)
                {
                    MailDatabaseService.SignalTrayUnreadSync();
                }
                logger?.Report($"[✓] {account.Name}: Streamed {emails.Count} email(s) successfully.");
            }
            catch (OperationCanceledException)
            {
                logger?.Report($"[!] {account.Name}: Fetch cancelled.");
            }
            catch (Exception ex)
            {
                logger?.Report($"[!] {account.Name} Error: {ex.Message}");
            }

            return emails;
        }

        public async Task<List<EmailItem>> FetchAllAccountsParallelAsync(
            IEnumerable<EmailAccount> accounts,
            AppSettings settings,
            IProgress<string>? logger = null,
            Action<EmailItem>? onEmailFetched = null,
            CancellationToken ct = default,
            MailFolderType folderType = MailFolderType.Inbox)
        {
            var tasks = accounts
                .Where(a => a.IsEnabled)
                .Select(acc => FetchEmailsFromAccountAsync(acc, settings, logger, onEmailFetched, ct, folderType));

            var results = await Task.WhenAll(tasks);
            var allEmails = results.SelectMany(r => r)
                .OrderByDescending(e => e.Date)
                .ToList();

            return allEmails;
        }

        public static EmailItem BuildEmailItemFromMessage(
            MimeMessage message,
            EmailAccount account,
            uint uid,
            uint uidValidity,
            MailFolderType folderType,
            bool isRead)
        {
            string cleanBody = ExtractAndCleanBody(message);
            var (displayText, displayRtf, extractedLinks) = ExtractDisplayContent(message);
            bool isMailingList = DetectMailingListHeaders(message);
            bool hasNewsletterFooter = DetectNewsletterFooter(cleanBody) || DetectNewsletterFooter(message.HtmlBody);

            var detectedAttachments = new List<EmailAttachmentInfo>();
            int partIdx = 0;
            foreach (var attachment in message.Attachments)
            {
                string fileName = "";
                long size = 0;
                string mimeType = attachment.ContentType?.MimeType ?? "application/octet-stream";
                string? contentId = attachment.ContentId;

                if (attachment is MimePart mimePart)
                {
                    fileName = mimePart.FileName ?? mimePart.ContentDisposition?.FileName ?? "";
                    if (mimePart.Content != null && mimePart.Content.Stream != null)
                    {
                        try { size = mimePart.Content.Stream.Length; } catch { }
                    }
                    if (size == 0 && mimePart.ContentDisposition?.Size != null)
                    {
                        size = mimePart.ContentDisposition.Size.Value;
                    }
                }
                else if (attachment is MessagePart msgPart)
                {
                    fileName = msgPart.ContentDisposition?.FileName ?? "message.eml";
                }

                if (string.IsNullOrWhiteSpace(fileName))
                {
                    fileName = $"attachment_{partIdx + 1}";
                }

                detectedAttachments.Add(new EmailAttachmentInfo
                {
                    FileName = fileName,
                    FileSizeBytes = size,
                    MimeType = mimeType,
                    ContentId = contentId,
                    PartIndex = partIdx++
                });
            }

            return new EmailItem
            {
                Id = $"{account.Id}:{(int)folderType}:{uid}",
                AccountId = account.Id,
                UniqueId = uid,
                UidValidity = uidValidity,
                AccountName = account.Name,
                AccountEmail = account.Email,
                Subject = string.IsNullOrWhiteSpace(message.Subject) ? "(No Subject)" : message.Subject,
                Sender = message.From.Mailboxes.FirstOrDefault()?.ToString() ?? "(Unknown Sender)",
                Date = message.Date,
                MessageId = message.MessageId,
                InReplyTo = message.InReplyTo,
                References = message.References?.ToList() ?? new List<string>(),
                RawBody = message.TextBody ?? message.HtmlBody ?? string.Empty,
                HtmlBody = message.HtmlBody,
                CleanBody = cleanBody,
                DisplayBody = displayText,
                DisplayRtf = displayRtf,
                ExtractedLinks = extractedLinks,
                Attachments = detectedAttachments,
                IsRead = isRead,
                Folder = folderType,
                Status = SummaryState.Pending,
                IsMailingList = isMailingList,
                HasNewsletterFooter = hasNewsletterFooter,
                IsBodyLoaded = true
            };
        }

        public static async Task<EmailItem?> FetchEmailWithoutAttachmentsAsync(
            IMailFolder folder,
            EmailAccount account,
            UniqueId uid,
            uint uidValidity,
            MailFolderType folderType,
            bool isRead,
            CancellationToken ct = default)
        {
            var summaries = await folder.FetchAsync(new[] { uid }, CreateNoAttachmentFetchRequest(), ct);
            var summary = summaries.FirstOrDefault();
            if (summary == null) return null;

            return await FetchEmailWithoutAttachmentsAsync(folder, account, summary, uidValidity, folderType, isRead, ct);
        }

        public static async Task<EmailItem> FetchEmailWithoutAttachmentsAsync(
            IMailFolder folder,
            EmailAccount account,
            IMessageSummary summary,
            uint uidValidity,
            MailFolderType folderType,
            bool isRead,
            CancellationToken ct = default)
        {
            BodyPartText? textPart = summary.TextBody;
            BodyPartText? htmlPart = summary.HtmlBody;

            if (textPart == null && htmlPart == null && summary.BodyParts != null)
            {
                var nonAttachmentTexts = summary.BodyParts.OfType<BodyPartText>().Where(bp => !bp.IsAttachment).ToList();
                textPart = nonAttachmentTexts.FirstOrDefault(bp => bp.IsPlain);
                htmlPart = nonAttachmentTexts.FirstOrDefault(bp => bp.IsHtml);
            }

            string? textBody = null;
            if (textPart != null)
            {
                using var entity = await folder.GetBodyPartAsync(summary.UniqueId, textPart, ct);
                if (entity is TextPart tp)
                {
                    textBody = tp.Text;
                }
            }

            string? htmlBody = null;
            if (htmlPart != null)
            {
                using var entity = await folder.GetBodyPartAsync(summary.UniqueId, htmlPart, ct);
                if (entity is TextPart hp)
                {
                    htmlBody = hp.Text;
                }
            }

            string cleanBody = ExtractAndCleanBody(textBody, htmlBody);
            var (displayText, displayRtf, extractedLinks) = ExtractDisplayContent(textBody, htmlBody);
            bool isMailingList = DetectMailingListHeaders(summary.Headers);
            bool hasNewsletterFooter = DetectNewsletterFooter(cleanBody) || DetectNewsletterFooter(htmlBody);

            var detectedAttachments = new List<EmailAttachmentInfo>();
            int partIdx = 0;
            if (summary.Attachments != null)
            {
                foreach (var att in summary.Attachments)
                {
                    string fileName = att.FileName ?? att.ContentDisposition?.FileName ?? "";
                    if (string.IsNullOrWhiteSpace(fileName))
                    {
                        fileName = $"attachment_{partIdx + 1}";
                    }

                    long size = 0;
                    if (att.ContentDisposition?.Size != null && att.ContentDisposition.Size.Value > 0)
                    {
                        size = att.ContentDisposition.Size.Value;
                    }
                    else if (att.Octets > 0)
                    {
                        size = string.Equals(att.ContentTransferEncoding, "base64", StringComparison.OrdinalIgnoreCase)
                            ? (long)att.Octets * 3L / 4L
                            : (long)att.Octets;
                    }

                    detectedAttachments.Add(new EmailAttachmentInfo
                    {
                        FileName = fileName,
                        FileSizeBytes = size,
                        MimeType = att.ContentType?.MimeType ?? "application/octet-stream",
                        ContentId = att.ContentId,
                        PartIndex = partIdx++,
                        PartSpecifier = att.PartSpecifier
                    });
                }
            }

            string subject = string.IsNullOrWhiteSpace(summary.Envelope?.Subject)
                ? "(No Subject)"
                : summary.Envelope.Subject;

            string sender = summary.Envelope?.From?.Mailboxes?.FirstOrDefault()?.ToString()
                ?? summary.Envelope?.From?.ToString()
                ?? "(Unknown Sender)";

            var date = summary.Envelope?.Date ?? summary.InternalDate ?? DateTimeOffset.UtcNow;

            return new EmailItem
            {
                Id = $"{account.Id}:{(int)folderType}:{summary.UniqueId.Id}",
                AccountId = account.Id,
                UniqueId = summary.UniqueId.Id,
                UidValidity = uidValidity,
                AccountName = account.Name,
                AccountEmail = account.Email,
                Subject = subject,
                Sender = sender,
                Date = date,
                MessageId = summary.Envelope?.MessageId,
                InReplyTo = summary.Envelope?.InReplyTo,
                References = summary.References?.ToList() ?? new List<string>(),
                RawBody = textBody ?? htmlBody ?? string.Empty,
                HtmlBody = htmlBody,
                CleanBody = cleanBody,
                DisplayBody = displayText,
                DisplayRtf = displayRtf,
                ExtractedLinks = extractedLinks,
                Attachments = detectedAttachments,
                IsRead = isRead,
                Folder = folderType,
                Status = SummaryState.Pending,
                IsMailingList = isMailingList,
                HasNewsletterFooter = hasNewsletterFooter,
                IsBodyLoaded = true
            };
        }

        public async Task<List<EmailItem>> SyncAccountFolderAsync(
            EmailAccount account,
            AppSettings settings,
            MailDatabaseService? mailDb,
            IProgress<string>? logger = null,
            Action<EmailItem>? onEmailSynced = null,
            Action<string, MailFolderType>? onFolderUidValidityReset = null,
            Action<string, MailFolderType, HashSet<uint>>? onServerUidsSynced = null,
            Action<string, MailFolderType, uint, bool>? onEmailReadFlagUpdated = null,
            CancellationToken ct = default,
            MailFolderType folderType = MailFolderType.Inbox)
        {
            var newlySynced = new List<EmailItem>();
            if (!account.IsEnabled) return newlySynced;

            if (mailDb == null || !settings.IsFolderDatabaseEnabled(folderType))
            {
                return await FetchEmailsFromAccountAsync(account, settings, logger, onEmailSynced, ct, folderType);
            }

            int folderRetentionDays = settings.GetFolderRetentionDays(folderType);
            string folderName = folderType.GetDisplayName();
            string retLabel = folderRetentionDays <= 0 ? "Forever" : $"{folderRetentionDays}d";

            using var client = new ImapClient();
            try
            {
                logger?.Report($"[*] Connecting to {account.Name} ({account.Email})...");
                client.Timeout = 15000;
                var sslOption = account.UseSsl ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.Auto;

                await client.ConnectAsync(account.Host, account.Port, sslOption, ct);
                await AuthenticateClientAsync(client, account, logger, ct);

                var targetFolder = await ResolveFolderAsync(client, folderType, ct);
                if (targetFolder == null)
                {
                    logger?.Report($"[-] {account.Name}: {folderType.GetDisplayName()} folder not found on server.");
                    await client.DisconnectAsync(true, ct);
                    return newlySynced;
                }

                bool markAsSeenOnFetch = settings.GetEffectiveReadSyncMode() == ReadStatusSyncMode.DuringFetch;
                var folderAccess = (markAsSeenOnFetch && folderType == MailFolderType.Inbox)
                    ? FolderAccess.ReadWrite
                    : FolderAccess.ReadOnly;

                await targetFolder.OpenAsync(folderAccess, ct);

                bool isInboxUnreadOnly = folderType == MailFolderType.Inbox && settings.OnlyUnread;
                var searchQuery = isInboxUnreadOnly ? SearchQuery.NotSeen : SearchQuery.All;
                var uids = await targetFolder.SearchAsync(searchQuery, ct);

                uint uidValidity = targetFolder.UidValidity;
                var existingStates = mailDb.GetFolderUidStates(account.Id, folderType);

                if (uids.Count == 0)
                {
                    bool reset = mailDb.SyncFolderFlagsAndDeletions(
                        account.Id,
                        folderType,
                        uidValidity,
                        allServerUids: isInboxUnreadOnly ? null : Array.Empty<uint>(),
                        readFlagUpdates: isInboxUnreadOnly ? new Dictionary<uint, bool>() : null,
                        unreadCount: 0,
                        out int removedFromDb,
                        out int flagsUpdated,
                        markMissingUnreadAsRead: isInboxUnreadOnly);

                    if (reset)
                    {
                        logger?.Report($"[!] [DB] {account.Name} ({folderName}): UIDVALIDITY changed; cleared local cache.");
                        onFolderUidValidityReset?.Invoke(account.Id, folderType);
                    }
                    else
                    {
                        if (removedFromDb > 0 || flagsUpdated > 0)
                        {
                            logger?.Report($"[*] [DB] {account.Name} ({folderName}): Updated local cache ({removedFromDb} removed, {flagsUpdated} flag(s) updated).");
                        }
                        if (!isInboxUnreadOnly)
                        {
                            onServerUidsSynced?.Invoke(account.Id, folderType, new HashSet<uint>());
                        }
                    }

                    logger?.Report($"[✓] {account.Name}: {folderName} is empty.");
                    await client.DisconnectAsync(true, ct);
                    return newlySynced;
                }

                var serverUidSet = uids.Select(u => u.Id).ToHashSet();
                var targetUids = uids.Reverse().Take(settings.MaxEmailsPerAccount).ToList();

                // Fetch lightweight Flags for target UIDs + up to 200 cached UIDs still on server
                var flagQuerySet = new HashSet<uint>(targetUids.Select(u => u.Id));
                int extraCount = 0;
                foreach (uint cachedUid in existingStates.Keys)
                {
                    if (extraCount >= 200) break;
                    if (serverUidSet.Contains(cachedUid) && flagQuerySet.Add(cachedUid))
                    {
                        extraCount++;
                    }
                }

                var flagQueryUids = flagQuerySet.Select(id => new UniqueId(id)).ToList();
                var summaries = await targetFolder.FetchAsync(flagQueryUids, MessageSummaryItems.Flags | MessageSummaryItems.UniqueId, ct);

                var flagDict = new Dictionary<uint, bool>(summaries.Count);
                foreach (var s in summaries)
                {
                    bool isRead = s.Flags.HasValue && s.Flags.Value.HasFlag(MessageFlags.Seen);
                    flagDict[s.UniqueId.Id] = isRead;
                }

                int unreadCount = isInboxUnreadOnly
                    ? uids.Count
                    : flagDict.Count(kv => !kv.Value);

                bool uidValidityReset = mailDb.SyncFolderFlagsAndDeletions(
                    account.Id,
                    folderType,
                    uidValidity,
                    allServerUids: isInboxUnreadOnly ? null : serverUidSet,
                    readFlagUpdates: flagDict,
                    unreadCount: unreadCount,
                    out int removedFromDb2,
                    out int flagsUpdated2,
                    markMissingUnreadAsRead: isInboxUnreadOnly);

                if (uidValidityReset)
                {
                    existingStates.Clear();
                    logger?.Report($"[!] [DB] {account.Name} ({folderName}): Server UIDVALIDITY changed; cleared local cache for resync.");
                    onFolderUidValidityReset?.Invoke(account.Id, folderType);
                }
                else
                {
                    if (removedFromDb2 > 0 || flagsUpdated2 > 0)
                    {
                        logger?.Report($"[*] [DB] {account.Name} ({folderName}): Synced cache metadata ({removedFromDb2} removed, {flagsUpdated2} flag(s) updated).");
                    }

                    if (!isInboxUnreadOnly)
                    {
                        onServerUidsSynced?.Invoke(account.Id, folderType, serverUidSet);
                    }

                    foreach (var kv in flagDict)
                    {
                        if (existingStates.TryGetValue(kv.Key, out var cached) && cached.IsRead != kv.Value)
                        {
                            onEmailReadFlagUpdated?.Invoke(account.Id, folderType, kv.Key, kv.Value);
                        }
                    }
                }

                var uidsToDownload = targetUids
                    .Where(u => !existingStates.TryGetValue(u.Id, out var st) || !st.HasFullBody)
                    .ToList();

                int cachedInWindow = targetUids.Count - uidsToDownload.Count;
                logger?.Report($"[*] {account.Name} ({folderName}): {uids.Count} on server ({cachedInWindow} cached in DB, {uidsToDownload.Count} new/missing to fetch, no attachments).");

                int storedCount = 0;
                int skippedRetentionCount = 0;
                int skippedInvalidCount = 0;

                if (uidsToDownload.Count > 0)
                {
                    var downloadSummaries = await targetFolder.FetchAsync(uidsToDownload, CreateNoAttachmentFetchRequest(), ct);
                    var downloadSummaryByUid = downloadSummaries.ToDictionary(s => s.UniqueId);

                    foreach (var uid in uidsToDownload)
                    {
                        if (ct.IsCancellationRequested) break;

                        try
                        {
                            if (!downloadSummaryByUid.TryGetValue(uid, out var summary)) continue;
                            bool isRead = flagDict.TryGetValue(uid.Id, out bool seen)
                                ? seen
                                : (summary.Flags.HasValue && summary.Flags.Value.HasFlag(MessageFlags.Seen));

                            var emailItem = await FetchEmailWithoutAttachmentsAsync(
                                targetFolder,
                                account,
                                summary,
                                uidValidity,
                                folderType,
                                isRead,
                                ct);

                            var upsertRes = mailDb.UpsertEmail(
                                emailItem,
                                folderRetentionDays,
                                markNotified: false,
                                preserveExistingSummary: true);

                            storedCount += upsertRes.StoredCount;
                            skippedRetentionCount += upsertRes.SkippedByRetentionCount;
                            skippedInvalidCount += upsertRes.SkippedInvalidCount;

                            newlySynced.Add(emailItem);
                            onEmailSynced?.Invoke(emailItem);
                        }
                        catch (Exception ex)
                        {
                            logger?.Report($"[!] Failed to sync message UID {uid}: {ex.Message}");
                        }
                    }
                }

                if (markAsSeenOnFetch && folderType == MailFolderType.Inbox)
                {
                    var unreadToMarkSet = new HashSet<uint>();
                    foreach (var item in newlySynced)
                    {
                        if (!item.IsRead && item.UniqueId > 0)
                        {
                            unreadToMarkSet.Add(item.UniqueId);
                        }
                    }
                    foreach (var uid in targetUids)
                    {
                        if (flagDict.TryGetValue(uid.Id, out bool seen) && !seen)
                        {
                            unreadToMarkSet.Add(uid.Id);
                        }
                    }

                    if (unreadToMarkSet.Count > 0)
                    {
                        var unreadUidsToMark = unreadToMarkSet.Select(id => new UniqueId(id)).ToList();
                        await targetFolder.AddFlagsAsync(unreadUidsToMark, MessageFlags.Seen, true, ct);

                        foreach (var item in newlySynced)
                        {
                            if (unreadToMarkSet.Contains(item.UniqueId))
                            {
                                item.IsRead = true;
                            }
                        }

                        mailDb.UpdateEmailReadStatus(account.Id, folderType, unreadToMarkSet, isRead: true);

                        foreach (uint markedUid in unreadToMarkSet)
                        {
                            onEmailReadFlagUpdated?.Invoke(account.Id, folderType, markedUid, true);
                        }

                        MailDatabaseService.SignalTrayUnreadSync();
                    }
                }

                await client.DisconnectAsync(true, ct);
                if (uidsToDownload.Count == 0)
                {
                    logger?.Report($"[✓] [DB] {account.Name} ({folderName}): Up to date — {cachedInWindow} message(s) served from encrypted cache.");
                }
                else if (skippedRetentionCount > 0)
                {
                    logger?.Report($"[✓] [DB] {account.Name} ({folderName}): Synced {newlySynced.Count} message(s) — stored {storedCount}, skipped {skippedRetentionCount} older than {retLabel} retention.");
                }
                else
                {
                    logger?.Report($"[✓] [DB] {account.Name} ({folderName}): Synced {newlySynced.Count} message(s) — stored {storedCount} in encrypted database (retention: {retLabel}).");
                }

                if (skippedInvalidCount > 0)
                {
                    logger?.Report($"[!] [DB] {account.Name} ({folderName}): Skipped {skippedInvalidCount} message(s) due to missing AccountId/UID.");
                }
            }
            catch (OperationCanceledException)
            {
                logger?.Report($"[!] {account.Name}: Sync cancelled.");
            }
            catch (Exception ex)
            {
                logger?.Report($"[!] {account.Name} Sync Error: {ex.Message}");
            }

            return newlySynced;
        }

        public async Task<List<EmailItem>> SyncAllAccountsParallelAsync(
            IEnumerable<EmailAccount> accounts,
            AppSettings settings,
            MailDatabaseService? mailDb,
            IProgress<string>? logger = null,
            Action<EmailItem>? onEmailSynced = null,
            Action<string, MailFolderType>? onFolderUidValidityReset = null,
            Action<string, MailFolderType, HashSet<uint>>? onServerUidsSynced = null,
            Action<string, MailFolderType, uint, bool>? onEmailReadFlagUpdated = null,
            CancellationToken ct = default,
            MailFolderType folderType = MailFolderType.Inbox)
        {
            var tasks = accounts
                .Where(a => a.IsEnabled)
                .Select(acc => SyncAccountFolderAsync(
                    acc,
                    settings,
                    mailDb,
                    logger,
                    onEmailSynced,
                    onFolderUidValidityReset,
                    onServerUidsSynced,
                    onEmailReadFlagUpdated,
                    ct,
                    folderType));

            var results = await Task.WhenAll(tasks);
            return results.SelectMany(r => r)
                .OrderByDescending(e => e.Date)
                .ToList();
        }

        public async Task<bool> DeleteEmailsAsync(
            EmailAccount account,
            IEnumerable<uint> uids,
            MailFolderType folderType = MailFolderType.Inbox,
            IProgress<string>? logger = null,
            CancellationToken ct = default)
        {
            var uidList = uids.Where(u => u > 0).Select(u => new UniqueId(u)).ToList();
            if (uidList.Count == 0 || !account.IsEnabled) return true;

            using var client = new ImapClient();
            try
            {
                logger?.Report($"[*] Connecting to {account.Name} to delete {uidList.Count} message(s) from {folderType.GetDisplayName()}...");
                client.Timeout = 15000;
                var sslOption = account.UseSsl ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.Auto;

                await client.ConnectAsync(account.Host, account.Port, sslOption, ct);
                await AuthenticateClientAsync(client, account, logger, ct);

                var sourceFolder = await ResolveFolderAsync(client, folderType, ct);
                if (sourceFolder == null)
                {
                    logger?.Report($"[!] {account.Name}: Could not resolve folder '{folderType.GetDisplayName()}' for deletion.");
                    return false;
                }

                await sourceFolder.OpenAsync(FolderAccess.ReadWrite, ct);

                if (folderType == MailFolderType.Trash)
                {
                    // Already in Trash: permanently delete
                    await sourceFolder.AddFlagsAsync(uidList, MessageFlags.Deleted, true, ct);
                    await sourceFolder.ExpungeAsync(ct);
                }
                else
                {
                    // Try to move to Trash if available, otherwise mark Deleted and Expunge
                    IMailFolder? trashFolder = null;
                    try
                    {
                        trashFolder = await ResolveFolderAsync(client, MailFolderType.Trash, ct);
                    }
                    catch { }

                    bool moved = false;
                    if (trashFolder != null && trashFolder.FullName != sourceFolder.FullName)
                    {
                        try
                        {
                            await sourceFolder.MoveToAsync(uidList, trashFolder, ct);
                            moved = true;
                        }
                        catch (Exception ex)
                        {
                            logger?.Report($"[!] {account.Name}: Move to Trash failed ({ex.Message}), falling back to direct delete.");
                        }
                    }

                    if (!moved)
                    {
                        await sourceFolder.AddFlagsAsync(uidList, MessageFlags.Deleted, true, ct);
                        await sourceFolder.ExpungeAsync(ct);
                    }
                }

                await client.DisconnectAsync(true, ct);
                logger?.Report($"[✓] {account.Name}: Successfully deleted {uidList.Count} message(s) from {folderType.GetDisplayName()}.");
                return true;
            }
            catch (OperationCanceledException)
            {
                logger?.Report($"[!] {account.Name}: Deletion cancelled.");
                return false;
            }
            catch (Exception ex)
            {
                logger?.Report($"[!] {account.Name} Delete Error: {ex.Message}");
                return false;
            }
        }

        public async Task<bool> ArchiveEmailsAsync(
            EmailAccount account,
            IEnumerable<uint> uids,
            MailFolderType folderType = MailFolderType.Inbox,
            IProgress<string>? logger = null,
            CancellationToken ct = default)
        {
            var uidList = uids.Where(u => u > 0).Select(u => new UniqueId(u)).ToList();
            if (uidList.Count == 0 || !account.IsEnabled) return true;

            using var client = new ImapClient();
            try
            {
                logger?.Report($"[*] Connecting to {account.Name} to archive {uidList.Count} message(s) from {folderType.GetDisplayName()}...");
                client.Timeout = 15000;
                var sslOption = account.UseSsl ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.Auto;

                await client.ConnectAsync(account.Host, account.Port, sslOption, ct);
                await AuthenticateClientAsync(client, account, logger, ct);

                var sourceFolder = await ResolveFolderAsync(client, folderType, ct);
                if (sourceFolder == null)
                {
                    logger?.Report($"[!] {account.Name}: Could not resolve folder '{folderType.GetDisplayName()}' for archival.");
                    return false;
                }

                await sourceFolder.OpenAsync(FolderAccess.ReadWrite, ct);

                // Look for standard Archive folder
                IMailFolder? targetFolder = null;
                try
                {
                    targetFolder = await ResolveFolderAsync(client, MailFolderType.Archive, ct);
                }
                catch { }

                bool moved = false;
                if (targetFolder != null && targetFolder.FullName != sourceFolder.FullName)
                {
                    try
                    {
                        await sourceFolder.MoveToAsync(uidList, targetFolder, ct);
                        moved = true;
                    }
                    catch (Exception ex)
                    {
                        logger?.Report($"[!] {account.Name}: Move to Archive failed ({ex.Message}), falling back to mark seen.");
                    }
                }

                if (!moved)
                {
                    // If no dedicated archive folder exists or move failed, mark as Seen and remove from folder via Deleted+Expunge
                    await sourceFolder.AddFlagsAsync(uidList, MessageFlags.Seen, true, ct);
                    await sourceFolder.AddFlagsAsync(uidList, MessageFlags.Deleted, true, ct);
                    await sourceFolder.ExpungeAsync(ct);
                }

                await client.DisconnectAsync(true, ct);
                logger?.Report($"[✓] {account.Name}: Successfully archived {uidList.Count} message(s) from {folderType.GetDisplayName()}.");
                return true;
            }
            catch (OperationCanceledException)
            {
                logger?.Report($"[!] {account.Name}: Archive cancelled.");
                return false;
            }
            catch (Exception ex)
            {
                logger?.Report($"[!] {account.Name} Archive Error: {ex.Message}");
                return false;
            }
        }

        public async Task DeleteEmailsBatchAsync(
            IEnumerable<EmailItem> emails,
            IEnumerable<EmailAccount> accounts,
            IProgress<string>? logger = null,
            CancellationToken ct = default)
        {
            var emailList = emails.ToList();
            if (emailList.Count == 0) return;

            var accList = accounts.ToList();
            var grouped = emailList.GroupBy(e => (
                Account: accList.FirstOrDefault(a => 
                    (!string.IsNullOrEmpty(e.AccountEmail) && string.Equals(a.Email, e.AccountEmail, StringComparison.OrdinalIgnoreCase)) ||
                    (!string.IsNullOrEmpty(e.AccountName) && string.Equals(a.Name, e.AccountName, StringComparison.OrdinalIgnoreCase))),
                Folder: e.Folder
            ));

            var tasks = new List<Task>();
            foreach (var group in grouped)
            {
                var account = group.Key.Account;
                var folder = group.Key.Folder;
                if (account == null) continue;

                var uids = group.Select(e => e.UniqueId).Where(u => u > 0).Distinct().ToList();
                if (uids.Count == 0) continue;

                tasks.Add(DeleteEmailsAsync(account, uids, folder, logger, ct));
            }

            await Task.WhenAll(tasks);
        }

        public async Task ArchiveEmailsBatchAsync(
            IEnumerable<EmailItem> emails,
            IEnumerable<EmailAccount> accounts,
            IProgress<string>? logger = null,
            CancellationToken ct = default)
        {
            var emailList = emails.ToList();
            if (emailList.Count == 0) return;

            var accList = accounts.ToList();
            var grouped = emailList.GroupBy(e => (
                Account: accList.FirstOrDefault(a => 
                    (!string.IsNullOrEmpty(e.AccountEmail) && string.Equals(a.Email, e.AccountEmail, StringComparison.OrdinalIgnoreCase)) ||
                    (!string.IsNullOrEmpty(e.AccountName) && string.Equals(a.Name, e.AccountName, StringComparison.OrdinalIgnoreCase))),
                Folder: e.Folder
            ));

            var tasks = new List<Task>();
            foreach (var group in grouped)
            {
                var account = group.Key.Account;
                var folder = group.Key.Folder;
                if (account == null) continue;

                var uids = group.Select(e => e.UniqueId).Where(u => u > 0).Distinct().ToList();
                if (uids.Count == 0) continue;

                tasks.Add(ArchiveEmailsAsync(account, uids, folder, logger, ct));
            }

            await Task.WhenAll(tasks);
        }

        public async Task<bool> MoveToInboxEmailsAsync(
            EmailAccount account,
            IEnumerable<uint> uids,
            MailFolderType sourceFolderType = MailFolderType.Spam,
            IProgress<string>? logger = null,
            CancellationToken ct = default)
        {
            var uidList = uids.Where(u => u > 0).Select(u => new UniqueId(u)).ToList();
            if (uidList.Count == 0 || !account.IsEnabled) return true;

            using var client = new ImapClient();
            try
            {
                logger?.Report($"[*] Connecting to {account.Name} to move {uidList.Count} message(s) from {sourceFolderType.GetDisplayName()} to Inbox...");
                client.Timeout = 15000;
                var sslOption = account.UseSsl ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.Auto;

                await client.ConnectAsync(account.Host, account.Port, sslOption, ct);
                await AuthenticateClientAsync(client, account, logger, ct);

                var sourceFolder = await ResolveFolderAsync(client, sourceFolderType, ct);
                if (sourceFolder == null)
                {
                    logger?.Report($"[!] {account.Name}: Could not resolve folder '{sourceFolderType.GetDisplayName()}' for move to Inbox.");
                    return false;
                }

                await sourceFolder.OpenAsync(FolderAccess.ReadWrite, ct);

                var targetFolder = await ResolveFolderAsync(client, MailFolderType.Inbox, ct);
                if (targetFolder == null)
                {
                    logger?.Report($"[!] {account.Name}: Could not resolve Inbox folder.");
                    return false;
                }

                bool moved = false;
                if (targetFolder.FullName != sourceFolder.FullName)
                {
                    try
                    {
                        await sourceFolder.MoveToAsync(uidList, targetFolder, ct);
                        moved = true;
                    }
                    catch (Exception ex)
                    {
                        logger?.Report($"[!] {account.Name}: Move to Inbox failed ({ex.Message}), attempting copy + delete fallback.");
                        try
                        {
                            await sourceFolder.CopyToAsync(uidList, targetFolder, ct);
                            await sourceFolder.AddFlagsAsync(uidList, MessageFlags.Deleted, true, ct);
                            await sourceFolder.ExpungeAsync(ct);
                            moved = true;
                        }
                        catch (Exception copyEx)
                        {
                            logger?.Report($"[!] {account.Name}: Copy fallback failed: {copyEx.Message}");
                        }
                    }
                }

                await client.DisconnectAsync(true, ct);
                if (moved)
                {
                    logger?.Report($"[✓] {account.Name}: Successfully moved {uidList.Count} message(s) from {sourceFolderType.GetDisplayName()} to Inbox.");
                }
                return moved;
            }
            catch (OperationCanceledException)
            {
                logger?.Report($"[!] {account.Name}: Move to Inbox cancelled.");
                return false;
            }
            catch (Exception ex)
            {
                logger?.Report($"[!] {account.Name} Move to Inbox Error: {ex.Message}");
                return false;
            }
        }

        public async Task MoveToInboxEmailsBatchAsync(
            IEnumerable<EmailItem> emails,
            IEnumerable<EmailAccount> accounts,
            IProgress<string>? logger = null,
            CancellationToken ct = default)
        {
            var emailList = emails.ToList();
            if (emailList.Count == 0) return;

            var accList = accounts.ToList();
            var grouped = emailList.GroupBy(e => (
                Account: accList.FirstOrDefault(a => 
                    (!string.IsNullOrEmpty(e.AccountEmail) && string.Equals(a.Email, e.AccountEmail, StringComparison.OrdinalIgnoreCase)) ||
                    (!string.IsNullOrEmpty(e.AccountName) && string.Equals(a.Name, e.AccountName, StringComparison.OrdinalIgnoreCase))),
                Folder: e.Folder
            ));

            var tasks = new List<Task>();
            foreach (var group in grouped)
            {
                var account = group.Key.Account;
                var folder = group.Key.Folder;
                if (account == null) continue;

                var uids = group.Select(e => e.UniqueId).Where(u => u > 0).Distinct().ToList();
                if (uids.Count == 0) continue;

                tasks.Add(MoveToInboxEmailsAsync(account, uids, folder, logger, ct));
            }

            await Task.WhenAll(tasks);
        }

        private static string ExtractAndCleanBody(MimeMessage message)
        {
            return ExtractAndCleanBody(message.TextBody, message.HtmlBody);
        }

        private static string ExtractAndCleanBody(string? textBody, string? htmlBody)
        {
            string raw = textBody ?? string.Empty;

            if (string.IsNullOrWhiteSpace(raw) && !string.IsNullOrWhiteSpace(htmlBody))
            {
                raw = ConvertHtmlToDisplayText(htmlBody);
            }

            if (string.IsNullOrWhiteSpace(raw))
            {
                return "(No text content in this email)";
            }

            // Strip tracking URLs and normalize whitespace
            raw = Regex.Replace(raw, @"https?://[^\s]+", "[link]");
            raw = Regex.Replace(raw, @"\r\n|\r|\n", "\r\n");
            raw = Regex.Replace(raw, @"(\r\n){3,}", "\r\n\r\n");

            return raw.Trim();
        }

        public static (string DisplayText, string? DisplayRtf, List<EmailLink> Links) ExtractDisplayContent(MimeMessage message)
        {
            return ExtractDisplayContent(message.TextBody, message.HtmlBody);
        }

        public static (string DisplayText, string? DisplayRtf, List<EmailLink> Links) ExtractDisplayContent(string? textBody, string? htmlBody)
        {
            string html = htmlBody ?? string.Empty;
            string text = textBody ?? string.Empty;
            var links = new List<EmailLink>();

            if (!string.IsNullOrWhiteSpace(html))
            {
                try
                {
                    string rtf = ConvertHtmlToRtf(html, links);
                    string displayText = ConvertHtmlToDisplayText(html);
                    return (displayText, rtf, links);
                }
                catch
                {
                    // Fallback to text if RTF generation has any issue
                }
            }

            if (!string.IsNullOrWhiteSpace(text))
            {
                try
                {
                    string rtf = ConvertPlainTextToRtf(text, links);
                    return (text.Trim(), rtf, links);
                }
                catch
                {
                    return (text.Trim(), null, links);
                }
            }

            return ("(No text content in this email)", null, links);
        }

        private static string ConvertHtmlToRtf(string html, List<EmailLink>? links = null)
        {
            if (string.IsNullOrWhiteSpace(html)) return string.Empty;

            // Remove scripts, styles, head, xml metadata
            html = Regex.Replace(html, @"<style[^>]*>.*?</style>", "", RegexOptions.Singleline | RegexOptions.IgnoreCase);
            html = Regex.Replace(html, @"<script[^>]*>.*?</script>", "", RegexOptions.Singleline | RegexOptions.IgnoreCase);
            html = Regex.Replace(html, @"<head[^>]*>.*?</head>", "", RegexOptions.Singleline | RegexOptions.IgnoreCase);
            html = Regex.Replace(html, @"<xml[^>]*>.*?</xml>", "", RegexOptions.Singleline | RegexOptions.IgnoreCase);

            // Replace anchor tags with RTF hyperlink field markers
            html = Regex.Replace(html, @"<a\s+[^>]*href=(?:""([^""]*)""|'([^']*)'|([^\s>]+))[^>]*>(.*?)</a>", m =>
            {
                string href = m.Groups[1].Value;
                if (string.IsNullOrEmpty(href)) href = m.Groups[2].Value;
                if (string.IsNullOrEmpty(href)) href = m.Groups[3].Value;
                string innerHtml = m.Groups[4].Value;

                bool hasMedia = Regex.IsMatch(innerHtml, @"<(?:img|svg|picture|figure|video)\b", RegexOptions.IgnoreCase);
                if (hasMedia && IsTrackingPixel(innerHtml))
                {
                    return "";
                }

                string innerText = Regex.Replace(innerHtml, @"<[^>]+>", " ");
                innerText = System.Net.WebUtility.HtmlDecode(innerText).Trim();
                href = System.Net.WebUtility.HtmlDecode(href).Trim();

                if (string.IsNullOrWhiteSpace(href)) return innerText;

                string altText = hasMedia ? GetCleanAltText(innerHtml) : "";
                string label;

                if (hasMedia && string.IsNullOrWhiteSpace(innerText))
                {
                    label = !string.IsNullOrWhiteSpace(altText) ? $"[Remote Content: {altText}]" : "[Remote Content]";
                }
                else if (!string.IsNullOrWhiteSpace(innerText))
                {
                    label = innerText;
                }
                else
                {
                    label = "[Remote Content]";
                }

                if (links != null && !links.Any(l => l.Text == label && l.Url == href))
                {
                    links.Add(new EmailLink { Text = label, Url = href });
                }

                string rtfHref = EscapeRtfUrl(href);
                string rtfText = EscapeRtf(label);

                return $@"@@RTFLINK_START@@{{\field{{\*\fldinst{{HYPERLINK ""{rtfHref}""}}}}{{\fldrslt{{\cf1\ul {rtfText}}}}}}}@@RTFLINK_END@@";
            }, RegexOptions.Singleline | RegexOptions.IgnoreCase);

            // Replace standalone <img> tags with [Remote Content] hyperlink pointing to src
            html = Regex.Replace(html, @"<img\s+[^>]*src=(?:""([^""]*)""|'([^']*)'|([^\s>]+))[^>]*>", m =>
            {
                string fullTag = m.Value;
                if (IsTrackingPixel(fullTag))
                {
                    return "";
                }

                string src = m.Groups[1].Value;
                if (string.IsNullOrEmpty(src)) src = m.Groups[2].Value;
                if (string.IsNullOrEmpty(src)) src = m.Groups[3].Value;
                src = System.Net.WebUtility.HtmlDecode(src).Trim();

                if (string.IsNullOrWhiteSpace(src) || src.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                {
                    return "";
                }

                string altText = GetCleanAltText(fullTag);
                string label = !string.IsNullOrWhiteSpace(altText) ? $"[Remote Content: {altText}]" : "[Remote Content]";

                if (links != null && !links.Any(l => l.Text == label && l.Url == src))
                {
                    links.Add(new EmailLink { Text = label, Url = src });
                }

                string rtfHref = EscapeRtfUrl(src);
                string rtfText = EscapeRtf(label);

                return $@"@@RTFLINK_START@@{{\field{{\*\fldinst{{HYPERLINK ""{rtfHref}""}}}}{{\fldrslt{{\cf1\ul {rtfText}}}}}}}@@RTFLINK_END@@";
            }, RegexOptions.Singleline | RegexOptions.IgnoreCase);

            // Structural tags
            html = Regex.Replace(html, @"<h[1-3][^>]*>", "\r\n\r\n", RegexOptions.IgnoreCase);
            html = Regex.Replace(html, @"</h[1-3]>", "\r\n\r\n", RegexOptions.IgnoreCase);
            html = Regex.Replace(html, @"<h[4-6][^>]*>", "\r\n", RegexOptions.IgnoreCase);
            html = Regex.Replace(html, @"</h[4-6]>", "\r\n", RegexOptions.IgnoreCase);
            html = Regex.Replace(html, @"<br\s*/?>", "\r\n", RegexOptions.IgnoreCase);
            html = Regex.Replace(html, @"</p>", "\r\n\r\n", RegexOptions.IgnoreCase);
            html = Regex.Replace(html, @"</div>", "\r\n", RegexOptions.IgnoreCase);
            html = Regex.Replace(html, @"</tr>", "\r\n", RegexOptions.IgnoreCase);
            html = Regex.Replace(html, @"<li[^>]*>", "\r\n• ", RegexOptions.IgnoreCase);
            html = Regex.Replace(html, @"</li>", "", RegexOptions.IgnoreCase);
            html = Regex.Replace(html, @"<hr\s*/?>", "\r\n---\r\n", RegexOptions.IgnoreCase);

            // Strip remaining HTML tags
            html = Regex.Replace(html, @"<[^>]+>", " ");

            // Process text segments while preserving @@RTFLINK markers
            var chunks = Regex.Split(html, @"(@@RTFLINK_START@@.*?@@RTFLINK_END@@)", RegexOptions.Singleline);
            var bodySb = new StringBuilder();

            foreach (var chunk in chunks)
            {
                if (chunk.StartsWith("@@RTFLINK_START@@") && chunk.EndsWith("@@RTFLINK_END@@"))
                {
                    string linkField = chunk.Substring("@@RTFLINK_START@@".Length, chunk.Length - "@@RTFLINK_START@@".Length - "@@RTFLINK_END@@".Length);
                    bodySb.Append(linkField);
                }
                else
                {
                    string decoded = System.Net.WebUtility.HtmlDecode(chunk);
                    bodySb.Append(EscapeRtf(decoded));
                }
            }

            string rtfBody = bodySb.ToString();
            // Normalize multiple paragraphs
            rtfBody = Regex.Replace(rtfBody, @"(\\par\s*){3,}", @"\par\par " + Environment.NewLine);

            var fullRtf = new StringBuilder();
            fullRtf.AppendLine(@"{\rtf1\ansi\ansicpg1252\deff0\nouicompat\deflang1033{\fonttbl{\f0\fnil\fcharset0 Segoe UI;}}");
            fullRtf.AppendLine(@"{\colortbl ;\red0\green102\blue204;\red30\green30\blue30;}");
            fullRtf.AppendLine(@"\viewkind4\uc1 ");
            fullRtf.AppendLine(@"\pard\cf2\f0\fs20 ");
            fullRtf.Append(rtfBody.Trim());
            fullRtf.AppendLine(@"\par");
            fullRtf.AppendLine(@"}");

            return fullRtf.ToString();
        }

        private static string ConvertPlainTextToRtf(string text, List<EmailLink>? links = null)
        {
            if (string.IsNullOrWhiteSpace(text)) return string.Empty;

            var chunks = Regex.Split(text, @"(https?://[^\s<>""'{}|\^\[\]`]+)");
            var bodySb = new StringBuilder();

            foreach (var chunk in chunks)
            {
                if (Regex.IsMatch(chunk, @"^https?://", RegexOptions.IgnoreCase))
                {
                    if (links != null && !links.Any(l => l.Url == chunk))
                    {
                        links.Add(new EmailLink { Text = chunk, Url = chunk });
                    }
                    string rtfHref = EscapeRtfUrl(chunk);
                    string rtfText = EscapeRtf(chunk);
                    bodySb.Append($@"{{\field{{\*\fldinst{{HYPERLINK ""{rtfHref}""}}}}{{\fldrslt{{\cf1\ul {rtfText}}}}}}}");
                }
                else
                {
                    bodySb.Append(EscapeRtf(chunk));
                }
            }

            var fullRtf = new StringBuilder();
            fullRtf.AppendLine(@"{\rtf1\ansi\ansicpg1252\deff0\nouicompat\deflang1033{\fonttbl{\f0\fnil\fcharset0 Segoe UI;}}");
            fullRtf.AppendLine(@"{\colortbl ;\red0\green102\blue204;\red30\green30\blue30;}");
            fullRtf.AppendLine(@"\viewkind4\uc1 ");
            fullRtf.AppendLine(@"\pard\cf2\f0\fs20 ");
            fullRtf.Append(bodySb.ToString().Trim());
            fullRtf.AppendLine(@"\par");
            fullRtf.AppendLine(@"}");

            return fullRtf.ToString();
        }

        private static string ConvertHtmlToDisplayText(string html)
        {
            if (string.IsNullOrWhiteSpace(html)) return string.Empty;

            html = Regex.Replace(html, @"<style[^>]*>.*?</style>", "", RegexOptions.Singleline | RegexOptions.IgnoreCase);
            html = Regex.Replace(html, @"<script[^>]*>.*?</script>", "", RegexOptions.Singleline | RegexOptions.IgnoreCase);
            html = Regex.Replace(html, @"<head[^>]*>.*?</head>", "", RegexOptions.Singleline | RegexOptions.IgnoreCase);

            // 1. Turn anchor tags into Text or [Remote Content]
            html = Regex.Replace(html, @"<a\s+[^>]*href=(?:""([^""]*)""|'([^']*)'|([^\s>]+))[^>]*>(.*?)</a>", m =>
            {
                string href = m.Groups[1].Value;
                if (string.IsNullOrEmpty(href)) href = m.Groups[2].Value;
                if (string.IsNullOrEmpty(href)) href = m.Groups[3].Value;
                string innerHtml = m.Groups[4].Value;

                bool hasMedia = Regex.IsMatch(innerHtml, @"<(?:img|svg|picture|figure|video)\b", RegexOptions.IgnoreCase);
                if (hasMedia && IsTrackingPixel(innerHtml)) return "";

                string innerText = Regex.Replace(innerHtml, @"<[^>]+>", " ");
                innerText = System.Net.WebUtility.HtmlDecode(innerText).Trim();
                href = System.Net.WebUtility.HtmlDecode(href).Trim();

                if (hasMedia && string.IsNullOrWhiteSpace(innerText))
                {
                    string alt = GetCleanAltText(innerHtml);
                    return !string.IsNullOrWhiteSpace(alt) ? $"[Remote Content: {alt}]" : "[Remote Content]";
                }

                if (string.IsNullOrWhiteSpace(innerText) || string.Equals(innerText, href, StringComparison.OrdinalIgnoreCase))
                {
                    return "[Remote Content]";
                }
                return innerText;
            }, RegexOptions.Singleline | RegexOptions.IgnoreCase);

            // 2. Turn standalone <img> into [Remote Content]
            html = Regex.Replace(html, @"<img\s+[^>]*src=(?:""([^""]*)""|'([^']*)'|([^\s>]+))[^>]*>", m =>
            {
                if (IsTrackingPixel(m.Value)) return "";

                string alt = GetCleanAltText(m.Value);
                return !string.IsNullOrWhiteSpace(alt) ? $"[Remote Content: {alt}]" : "[Remote Content]";
            }, RegexOptions.Singleline | RegexOptions.IgnoreCase);

            html = Regex.Replace(html, @"<br\s*/?>", "\r\n", RegexOptions.IgnoreCase);
            html = Regex.Replace(html, @"</p>", "\r\n\r\n", RegexOptions.IgnoreCase);
            html = Regex.Replace(html, @"</div>", "\r\n", RegexOptions.IgnoreCase);
            html = Regex.Replace(html, @"</tr>", "\r\n", RegexOptions.IgnoreCase);
            html = Regex.Replace(html, @"<li[^>]*>", "\r\n• ", RegexOptions.IgnoreCase);
            html = Regex.Replace(html, @"</li>", "", RegexOptions.IgnoreCase);

            html = Regex.Replace(html, @"<[^>]+>", " ");
            html = System.Net.WebUtility.HtmlDecode(html);
            html = Regex.Replace(html, @"\r\n|\r|\n", "\r\n");
            html = Regex.Replace(html, @"(\r\n){3,}", "\r\n\r\n");
            return html.Trim();
        }

        private static string EscapeRtf(string text)
        {
            if (string.IsNullOrEmpty(text)) return string.Empty;
            var sb = new StringBuilder(text.Length * 2);
            foreach (char c in text)
            {
                switch (c)
                {
                    case '\\': sb.Append(@"\\"); break;
                    case '{': sb.Append(@"\{"); break;
                    case '}': sb.Append(@"\}"); break;
                    case '\r': break;
                    case '\n': sb.Append(@"\par" + Environment.NewLine); break;
                    case '\t': sb.Append(@"\tab "); break;
                    default:
                        if (c > 127)
                        {
                            sb.Append(@"\u").Append((short)c).Append('?');
                        }
                        else
                        {
                            sb.Append(c);
                        }
                        break;
                }
            }
            return sb.ToString();
        }

        private static string EscapeRtfUrl(string url)
        {
            if (string.IsNullOrEmpty(url)) return string.Empty;
            return url.Replace(@"\", @"\\")
                      .Replace(@"""", @"\""")
                      .Replace("{", @"\{")
                      .Replace("}", @"\}");
        }

        private static bool DetectMailingListHeaders(MimeMessage message)
        {
            return DetectMailingListHeaders(message.Headers);
        }

        private static bool DetectMailingListHeaders(HeaderList? headers)
        {
            if (headers == null) return false;

            if (headers.Contains(HeaderId.ListUnsubscribe) ||
                headers.Contains(HeaderId.ListId) ||
                headers.Contains(HeaderId.ListPost) ||
                headers.Contains("List-Unsubscribe") ||
                headers.Contains("List-ID") ||
                headers.Contains("List-Post") ||
                headers.Contains("Feedback-ID") ||
                headers.Contains("X-Campaign") ||
                headers.Contains("X-Mailgun-Tag") ||
                headers.Contains("X-SES-Outgoing"))
            {
                return true;
            }

            if (headers.Contains(HeaderId.Precedence))
            {
                string prec = headers[HeaderId.Precedence] ?? "";
                if (prec.Contains("bulk", StringComparison.OrdinalIgnoreCase) ||
                    prec.Contains("list", StringComparison.OrdinalIgnoreCase) ||
                    prec.Contains("junk", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        public static bool DetectNewsletterFooter(string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return false;

            return Regex.IsMatch(
                text,
                @"(?:unsubscribe|opt[\s\-]out|email\s+preferences|manage\s+(?:your\s+)?subscription|manage\s+preferences|view\s+(?:this\s+email\s+)?in\s+browser|view\s+online|all\s+rights\s+reserved|privacy\s+policy\s*[|•\/\-]\s*terms|to\s+stop\s+receiving\s+these\s+emails|you\s+are\s+receiving\s+this\s+email\s+because|click\s+here\s+to\s+unsubscribe)",
                RegexOptions.IgnoreCase | RegexOptions.Multiline
            );
        }

        private static bool IsTrackingPixel(string tagOrHtml)
        {
            if (string.IsNullOrWhiteSpace(tagOrHtml)) return false;

            // Dimensions: width="0", width="1", height="0", height="1"
            if (Regex.IsMatch(tagOrHtml, @"\b(?:width|height)\s*=\s*[""']?[01](?:px)?[""']?", RegexOptions.IgnoreCase))
            {
                return true;
            }

            // Inline styles: display:none, width:0px, width:1px, height:0px, height:1px
            if (Regex.IsMatch(tagOrHtml, @"style\s*=\s*[""'][^""']*(?:display\s*:\s*none|width\s*:\s*[01]px|height\s*:\s*[01]px)", RegexOptions.IgnoreCase))
            {
                return true;
            }

            // Common tracking keywords in img source/tag
            if (Regex.IsMatch(tagOrHtml, @"(?:/pixel\b|/trk\b|/open\b|spacer\.gif|blank\.gif|clear\.gif)", RegexOptions.IgnoreCase))
            {
                return true;
            }

            return false;
        }

        private static string GetCleanAltText(string tagOrHtml)
        {
            if (string.IsNullOrWhiteSpace(tagOrHtml)) return string.Empty;

            var match = Regex.Match(tagOrHtml, @"alt=(?:""([^""]*)""|'([^']*)'|([^\s>]+))", RegexOptions.IgnoreCase);
            if (!match.Success) return string.Empty;

            string alt = match.Groups[1].Value;
            if (string.IsNullOrEmpty(alt)) alt = match.Groups[2].Value;
            if (string.IsNullOrEmpty(alt)) alt = match.Groups[3].Value;

            alt = System.Net.WebUtility.HtmlDecode(alt).Trim();

            // Ignore generic placeholders or excessively long alt texts
            if (string.IsNullOrWhiteSpace(alt) || 
                alt.Equals("image", StringComparison.OrdinalIgnoreCase) ||
                alt.Equals("spacer", StringComparison.OrdinalIgnoreCase) ||
                alt.Equals("blank", StringComparison.OrdinalIgnoreCase) ||
                alt.Equals("picture", StringComparison.OrdinalIgnoreCase) ||
                alt.Length > 40)
            {
                return string.Empty;
            }

            return alt;
        }

        /// <summary>
        /// Downloads an email attachment on demand using a single-shot IMAP connection.
        /// Immediately disconnects once streaming finishes. Zero persistent idle ports.
        /// </summary>
        public async Task<(bool Success, string Message)> DownloadAttachmentAsync(
            EmailAccount account,
            uint uniqueId,
            int partIndex,
            string fileName,
            string targetFilePath,
            IProgress<string>? logger = null,
            CancellationToken ct = default,
            MailFolderType folderType = MailFolderType.Inbox,
            string? partSpecifier = null)
        {
            using var client = new ImapClient();
            try
            {
                client.Timeout = 30000;
                var sslOption = account.UseSsl ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.Auto;

                logger?.Report($"[*] Connecting to {account.Name} to download attachment '{fileName}'...");
                await client.ConnectAsync(account.Host, account.Port, sslOption, ct);
                await AuthenticateClientAsync(client, account, logger, ct);

                var folder = await ResolveFolderAsync(client, folderType, ct);
                if (folder == null)
                {
                    await client.DisconnectAsync(true, ct);
                    return (false, $"Folder '{folderType.GetDisplayName()}' not found on server.");
                }

                await folder.OpenAsync(FolderAccess.ReadOnly, ct);

                var uid = new UniqueId(uniqueId);
                MimeEntity? targetEntity = null;
                MimeMessage? fallbackMessage = null;

                try
                {
                    var summaries = await folder.FetchAsync(new[] { uid }, MessageSummaryItems.BodyStructure, ct);
                    var bodyAttachments = summaries.FirstOrDefault()?.Attachments?.ToList();
                    if (bodyAttachments != null && bodyAttachments.Count > 0)
                    {
                        BodyPartBasic? matchedPart = null;
                        if (!string.IsNullOrWhiteSpace(partSpecifier))
                        {
                            matchedPart = bodyAttachments.FirstOrDefault(a =>
                                string.Equals(a.PartSpecifier, partSpecifier, StringComparison.OrdinalIgnoreCase));
                        }
                        if (matchedPart == null && partIndex >= 0 && partIndex < bodyAttachments.Count)
                        {
                            matchedPart = bodyAttachments[partIndex];
                        }
                        if (matchedPart == null && !string.IsNullOrWhiteSpace(fileName))
                        {
                            matchedPart = bodyAttachments.FirstOrDefault(a =>
                                string.Equals(a.FileName, fileName, StringComparison.OrdinalIgnoreCase) ||
                                string.Equals(a.ContentDisposition?.FileName, fileName, StringComparison.OrdinalIgnoreCase));
                        }

                        if (matchedPart != null)
                        {
                            targetEntity = await folder.GetBodyPartAsync(uid, matchedPart, ct);
                        }
                    }
                }
                catch
                {
                    // Fallback to full message fetch below if BODYSTRUCTURE lookup fails
                }

                if (targetEntity == null)
                {
                    fallbackMessage = await folder.GetMessageAsync(uid, ct);
                    var attachments = fallbackMessage.Attachments.ToList();

                    if (partIndex >= 0 && partIndex < attachments.Count)
                    {
                        targetEntity = attachments[partIndex];
                    }
                    else
                    {
                        targetEntity = attachments.FirstOrDefault(a =>
                            (a is MimePart mp && string.Equals(mp.FileName, fileName, StringComparison.OrdinalIgnoreCase)) ||
                            (a.ContentDisposition != null && string.Equals(a.ContentDisposition.FileName, fileName, StringComparison.OrdinalIgnoreCase)));
                    }
                }

                try
                {
                    if (targetEntity == null)
                    {
                        await client.DisconnectAsync(true, ct);
                        return (false, $"Attachment '{fileName}' not found in message.");
                    }

                    using (var outputStream = File.Create(targetFilePath))
                    {
                        if (targetEntity is MimePart mimePart && mimePart.Content != null)
                        {
                            await mimePart.Content.DecodeToAsync(outputStream, ct);
                        }
                        else if (targetEntity is MessagePart msgPart && msgPart.Message != null)
                        {
                            await msgPart.Message.WriteToAsync(outputStream, ct);
                        }
                        else
                        {
                            await targetEntity.WriteToAsync(outputStream, ct);
                        }
                    }
                }
                finally
                {
                    if (fallbackMessage != null)
                    {
                        fallbackMessage.Dispose();
                    }
                    else
                    {
                        targetEntity?.Dispose();
                    }
                }

                await client.DisconnectAsync(true, ct);
                logger?.Report($"[✓] Saved '{fileName}' to {targetFilePath}.");
                return (true, $"Attachment downloaded successfully: {fileName}");
            }
            catch (Exception ex)
            {
                logger?.Report($"[!] Failed to download attachment: {ex.Message}");
                return (false, $"Download error: {ex.Message}");
            }
        }

        /// <summary>
        /// Lightweight on-demand fetch of the original HTML body of an email for browser rendering (zero attachment bytes).
        /// </summary>
        public async Task<string?> FetchEmailHtmlBodyAsync(
            EmailAccount account,
            uint uniqueId,
            MailFolderType folderType = MailFolderType.Inbox,
            CancellationToken ct = default)
        {
            using var client = new ImapClient();
            try
            {
                client.Timeout = 20000;
                var sslOption = account.UseSsl ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.Auto;

                await client.ConnectAsync(account.Host, account.Port, sslOption, ct);
                await AuthenticateClientAsync(client, account, ct: ct);

                var folder = await ResolveFolderAsync(client, folderType, ct);
                if (folder == null) return null;

                await folder.OpenAsync(FolderAccess.ReadOnly, ct);

                var uid = new UniqueId(uniqueId);
                string? htmlBody = null;
                var summaries = await folder.FetchAsync(new[] { uid }, MessageSummaryItems.BodyStructure, ct);
                var summary = summaries.FirstOrDefault();
                var htmlPart = summary?.HtmlBody
                    ?? summary?.BodyParts?.OfType<BodyPartText>().FirstOrDefault(bp => !bp.IsAttachment && bp.IsHtml);

                if (htmlPart != null)
                {
                    using var entity = await folder.GetBodyPartAsync(uid, htmlPart, ct);
                    if (entity is TextPart tp)
                    {
                        htmlBody = tp.Text;
                    }
                }

                await client.DisconnectAsync(true, ct);
                return htmlBody;
            }
            catch
            {
                return null;
            }
        }

        public static async Task<IMailFolder?> ResolveFolderAsync(ImapClient client, MailFolderType folderType, CancellationToken ct = default)
        {
            switch (folderType)
            {
                case MailFolderType.Inbox:
                    return client.Inbox;

                case MailFolderType.Sent:
                {
                    try
                    {
                        var f = client.GetFolder(SpecialFolder.Sent);
                        if (f != null) return f;
                    }
                    catch { }

                    return await FindFolderByNamesAsync(client, ct, "sent", "sent items", "sent messages", "gesendet", "inbox.sent");
                }

                case MailFolderType.Archive:
                {
                    try
                    {
                        var f = client.GetFolder(SpecialFolder.Archive);
                        if (f != null) return f;
                    }
                    catch { }

                    try
                    {
                        var f = client.GetFolder(SpecialFolder.All);
                        if (f != null) return f;
                    }
                    catch { }

                    return await FindFolderByNamesAsync(client, ct, "archive", "archives", "all mail", "inbox.archive", "archiv");
                }

                case MailFolderType.Spam:
                {
                    try
                    {
                        var f = client.GetFolder(SpecialFolder.Junk);
                        if (f != null) return f;
                    }
                    catch { }

                    return await FindFolderByNamesAsync(client, ct, "junk", "spam", "bulk", "junk email", "junk e-mail", "inbox.junk", "unerwünscht");
                }

                case MailFolderType.Trash:
                {
                    try
                    {
                        var f = client.GetFolder(SpecialFolder.Trash);
                        if (f != null) return f;
                    }
                    catch { }

                    return await FindFolderByNamesAsync(client, ct, "trash", "deleted", "deleted items", "bin", "inbox.trash", "papierkorb");
                }

                default:
                    return client.Inbox;
            }
        }

        private static async Task<IMailFolder?> FindFolderByNamesAsync(ImapClient client, CancellationToken ct, params string[] candidateNames)
        {
            try
            {
                foreach (var ns in client.PersonalNamespaces)
                {
                    var root = await client.GetFolderAsync(ns.Path, ct);
                    var subfolders = await root.GetSubfoldersAsync(false, ct);
                    foreach (var folder in subfolders)
                    {
                        foreach (var name in candidateNames)
                        {
                            if (string.Equals(folder.Name, name, StringComparison.OrdinalIgnoreCase))
                            {
                                return folder;
                            }
                        }
                    }
                }
            }
            catch { }
            return null;
        }
        private static async Task AuthenticateClientAsync(
            ImapClient client, 
            EmailAccount account, 
            IProgress<string>? logger = null, 
            CancellationToken ct = default)
        {
            await OutlookOAuthService.AuthenticateMailServiceAsync(client, account, null, logger, ct);
        }

        // ==========================================
        // Agent-Safe IMAP Operations & Server Drafts
        // ==========================================

        private static async Task<ImapClient> ConnectAndAuthenticateAsync(
            EmailAccount account,
            int timeoutMs = 15000,
            IProgress<string>? logger = null,
            CancellationToken ct = default)
        {
            var client = new ImapClient { Timeout = timeoutMs };
            try
            {
                var sslOption = account.UseSsl ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.Auto;
                await client.ConnectAsync(account.Host, account.Port, sslOption, ct);
                await AuthenticateClientAsync(client, account, logger, ct);
                return client;
            }
            catch
            {
                client.Dispose();
                throw;
            }
        }

        public async Task<(bool Success, string Message)> SetReadStatusAsync(
            EmailAccount account,
            IEnumerable<uint> uids,
            MailFolderType folderType,
            bool isRead,
            IProgress<string>? logger = null,
            CancellationToken ct = default)
        {
            var uidList = uids.Where(u => u > 0).Distinct().Select(u => new UniqueId(u)).ToList();
            if (uidList.Count == 0) return (false, "No valid UIDs specified.");
            if (!account.IsEnabled) return (false, "Account is disabled.");

            try
            {
                using var client = await ConnectAndAuthenticateAsync(account, 15000, logger, ct);
                var folder = await ResolveFolderAsync(client, folderType, ct);
                if (folder == null)
                {
                    await client.DisconnectAsync(true, ct);
                    return (false, $"Folder '{folderType.GetDisplayName()}' could not be resolved.");
                }

                await folder.OpenAsync(FolderAccess.ReadWrite, ct);
                if (isRead)
                {
                    await folder.AddFlagsAsync(uidList, MessageFlags.Seen, true, ct);
                }
                else
                {
                    await folder.RemoveFlagsAsync(uidList, MessageFlags.Seen, true, ct);
                }

                await client.DisconnectAsync(true, ct);
                return (true, $"Marked {uidList.Count} message(s) as {(isRead ? "read" : "unread")}.");
            }
            catch (Exception ex)
            {
                return (false, $"Failed to update read status: {ex.Message}");
            }
        }

        /// <summary>
        /// Safely moves messages to Trash without EVER falling back to permanent deletion / Expunge.
        /// </summary>
        public Task<(bool Success, string Message)> SafeMoveToTrashAsync(
            EmailAccount account,
            IEnumerable<uint> uids,
            MailFolderType sourceFolderType,
            IProgress<string>? logger = null,
            CancellationToken ct = default)
        {
            if (sourceFolderType == MailFolderType.Trash)
            {
                return Task.FromResult((false, "Permanent deletion from Trash is blocked."));
            }
            return SafeMoveToFolderAsync(account, uids, sourceFolderType, MailFolderType.Trash, logger, ct);
        }

        public Task<(bool Success, string Message)> SafeArchiveEmailsAsync(
            EmailAccount account,
            IEnumerable<uint> uids,
            MailFolderType sourceFolderType,
            IProgress<string>? logger = null,
            CancellationToken ct = default)
        {
            return SafeMoveToFolderAsync(account, uids, sourceFolderType, MailFolderType.Archive, logger, ct);
        }

        public Task<(bool Success, string Message)> SafeMoveToInboxAsync(
            EmailAccount account,
            IEnumerable<uint> uids,
            MailFolderType sourceFolderType,
            IProgress<string>? logger = null,
            CancellationToken ct = default)
        {
            return SafeMoveToFolderAsync(account, uids, sourceFolderType, MailFolderType.Inbox, logger, ct);
        }

        private async Task<(bool Success, string Message)> SafeMoveToFolderAsync(
            EmailAccount account,
            IEnumerable<uint> uids,
            MailFolderType sourceFolderType,
            MailFolderType targetFolderType,
            IProgress<string>? logger,
            CancellationToken ct)
        {
            var uidList = uids.Where(u => u > 0).Distinct().Select(u => new UniqueId(u)).ToList();
            if (uidList.Count == 0) return (false, "No valid UIDs specified.");
            if (!account.IsEnabled) return (false, "Account is disabled.");
            if (sourceFolderType == targetFolderType)
            {
                return (true, $"Messages are already in {targetFolderType.GetDisplayName()}.");
            }

            try
            {
                using var client = await ConnectAndAuthenticateAsync(account, 15000, logger, ct);
                var sourceFolder = await ResolveFolderAsync(client, sourceFolderType, ct);
                if (sourceFolder == null)
                {
                    await client.DisconnectAsync(true, ct);
                    return (false, $"Source folder '{sourceFolderType.GetDisplayName()}' could not be resolved.");
                }

                var targetFolder = await ResolveFolderAsync(client, targetFolderType, ct);
                if (targetFolder == null || string.Equals(targetFolder.FullName, sourceFolder.FullName, StringComparison.OrdinalIgnoreCase))
                {
                    await client.DisconnectAsync(true, ct);
                    return (false, $"Target folder '{targetFolderType.GetDisplayName()}' is unavailable on this server; refusing unsafe fallback.");
                }

                await sourceFolder.OpenAsync(FolderAccess.ReadWrite, ct);
                await sourceFolder.MoveToAsync(uidList, targetFolder, ct);
                await client.DisconnectAsync(true, ct);
                return (true, $"Moved {uidList.Count} message(s) to {targetFolderType.GetDisplayName()}.");
            }
            catch (Exception ex)
            {
                return (false, $"Move to {targetFolderType.GetDisplayName()} failed: {ex.Message}");
            }
        }

        public async Task<EmailItem?> FetchSingleEmailByUidAsync(
            EmailAccount account,
            uint uid,
            MailFolderType folderType,
            IProgress<string>? logger = null,
            CancellationToken ct = default)
        {
            if (uid == 0 || !account.IsEnabled) return null;

            using var client = await ConnectAndAuthenticateAsync(account, 20000, logger, ct);
            var folder = await ResolveFolderAsync(client, folderType, ct);
            if (folder == null)
            {
                await client.DisconnectAsync(true, ct);
                return null;
            }

            await folder.OpenAsync(FolderAccess.ReadOnly, ct);
            var uniqueId = new UniqueId(uid);
            var summaries = await folder.FetchAsync(new[] { uniqueId }, CreateNoAttachmentFetchRequest(), ct);
            var summary = summaries.FirstOrDefault();
            if (summary == null)
            {
                await client.DisconnectAsync(true, ct);
                return null;
            }

            bool isRead = summary.Flags.HasValue && summary.Flags.Value.HasFlag(MessageFlags.Seen);
            var item = await FetchEmailWithoutAttachmentsAsync(folder, account, summary, folder.UidValidity, folderType, isRead, ct);
            await client.DisconnectAsync(true, ct);
            return item;
        }

        public async Task<List<EmailItem>> SearchServerEmailsAsync(
            EmailAccount account,
            MailFolderType folderType,
            string? query,
            string? sender,
            string? subject,
            DateTimeOffset? sinceUtc,
            DateTimeOffset? beforeUtc,
            bool unreadOnly,
            int limit = 25,
            IProgress<string>? logger = null,
            CancellationToken ct = default)
        {
            var results = new List<EmailItem>();
            if (!account.IsEnabled) return results;

            limit = Math.Clamp(limit, 1, 100);
            using var client = await ConnectAndAuthenticateAsync(account, 20000, logger, ct);
            var folder = await ResolveFolderAsync(client, folderType, ct);
            if (folder == null)
            {
                await client.DisconnectAsync(true, ct);
                return results;
            }

            await folder.OpenAsync(FolderAccess.ReadOnly, ct);

            SearchQuery searchQuery = unreadOnly ? SearchQuery.NotSeen : SearchQuery.All;
            if (!string.IsNullOrWhiteSpace(query))
            {
                var q = SearchQuery.SubjectContains(query)
                    .Or(SearchQuery.FromContains(query))
                    .Or(SearchQuery.BodyContains(query));
                searchQuery = searchQuery.And(q);
            }
            if (!string.IsNullOrWhiteSpace(sender))
            {
                searchQuery = searchQuery.And(SearchQuery.FromContains(sender));
            }
            if (!string.IsNullOrWhiteSpace(subject))
            {
                searchQuery = searchQuery.And(SearchQuery.SubjectContains(subject));
            }
            if (sinceUtc.HasValue)
            {
                searchQuery = searchQuery.And(SearchQuery.DeliveredAfter(sinceUtc.Value.UtcDateTime.Date));
            }
            if (beforeUtc.HasValue)
            {
                searchQuery = searchQuery.And(SearchQuery.DeliveredBefore(beforeUtc.Value.UtcDateTime.Date.AddDays(1)));
            }

            var uids = await folder.SearchAsync(searchQuery, ct);
            if (uids.Count > 0)
            {
                var targetUids = uids.Reverse().Take(limit).ToList();
                var summaries = await folder.FetchAsync(targetUids, CreateNoAttachmentFetchRequest(), ct);

                foreach (var summary in summaries.OrderByDescending(s => s.Envelope?.Date ?? s.InternalDate ?? DateTimeOffset.MinValue))
                {
                    bool isRead = summary.Flags.HasValue && summary.Flags.Value.HasFlag(MessageFlags.Seen);
                    string subj = string.IsNullOrWhiteSpace(summary.Envelope?.Subject) ? "(No Subject)" : summary.Envelope.Subject;
                    string from = summary.Envelope?.From?.Mailboxes?.FirstOrDefault()?.ToString()
                        ?? summary.Envelope?.From?.ToString()
                        ?? "(Unknown Sender)";
                    var date = summary.Envelope?.Date ?? summary.InternalDate ?? DateTimeOffset.UtcNow;

                    var detectedAttachments = new List<EmailAttachmentInfo>();
                    int partIdx = 0;
                    if (summary.Attachments != null)
                    {
                        foreach (var att in summary.Attachments)
                        {
                            string fileName = att.FileName ?? att.ContentDisposition?.FileName ?? $"attachment_{partIdx + 1}";
                            long size = att.ContentDisposition?.Size ?? (att.Octets > 0 ? (long)att.Octets : 0L);
                            detectedAttachments.Add(new EmailAttachmentInfo
                            {
                                FileName = fileName,
                                FileSizeBytes = size,
                                MimeType = att.ContentType?.MimeType ?? "application/octet-stream",
                                ContentId = att.ContentId,
                                PartIndex = partIdx++,
                                PartSpecifier = att.PartSpecifier
                            });
                        }
                    }

                    results.Add(new EmailItem
                    {
                        Id = $"{account.Id}:{(int)folderType}:{summary.UniqueId.Id}",
                        AccountId = account.Id,
                        UniqueId = summary.UniqueId.Id,
                        UidValidity = folder.UidValidity,
                        AccountName = account.Name,
                        AccountEmail = account.Email,
                        Subject = subj,
                        Sender = from,
                        Date = date,
                        MessageId = summary.Envelope?.MessageId,
                        InReplyTo = summary.Envelope?.InReplyTo,
                        References = summary.References?.ToList() ?? new List<string>(),
                        Attachments = detectedAttachments,
                        IsRead = isRead,
                        Folder = folderType,
                        IsBodyLoaded = false
                    });
                }
            }

            await client.DisconnectAsync(true, ct);
            return results;
        }

        public static async Task<IMailFolder?> ResolveDraftsFolderAsync(ImapClient client, CancellationToken ct = default)
        {
            try
            {
                var f = client.GetFolder(SpecialFolder.Drafts);
                if (f != null) return f;
            }
            catch { }

            return await FindFolderByNamesAsync(client, ct, "drafts", "draft", "taslaklar", "entwürfe", "inbox.drafts");
        }

        public async Task<List<MailDraft>> ListServerDraftsAsync(
            EmailAccount account,
            int limit = 50,
            IProgress<string>? logger = null,
            CancellationToken ct = default)
        {
            var drafts = new List<MailDraft>();
            if (!account.IsEnabled) return drafts;

            limit = Math.Clamp(limit, 1, 100);
            using var client = await ConnectAndAuthenticateAsync(account, 20000, logger, ct);
            var folder = await ResolveDraftsFolderAsync(client, ct);
            if (folder == null)
            {
                await client.DisconnectAsync(true, ct);
                return drafts;
            }

            await folder.OpenAsync(FolderAccess.ReadOnly, ct);
            var uids = await folder.SearchAsync(SearchQuery.All, ct);
            if (uids.Count > 0)
            {
                var targetUids = uids.Reverse().Take(limit).ToList();
                foreach (var uid in targetUids)
                {
                    if (ct.IsCancellationRequested) break;
                    try
                    {
                        var message = await folder.GetMessageAsync(uid, ct);
                        string body = !string.IsNullOrWhiteSpace(message.TextBody)
                            ? message.TextBody
                            : ExtractAndCleanBody(message);

                        drafts.Add(new MailDraft
                        {
                            Id = $"imap-{account.Id}-{folder.UidValidity}-{uid.Id}",
                            AccountId = account.Id,
                            AccountName = account.Name,
                            AccountEmail = account.Email,
                            Origin = DraftOrigin.Server,
                            CreatedBy = "imap",
                            To = string.Join(", ", message.To.Mailboxes.Select(m => m.ToString())),
                            Cc = string.Join(", ", message.Cc.Mailboxes.Select(m => m.ToString())),
                            Bcc = string.Join(", ", message.Bcc.Mailboxes.Select(m => m.ToString())),
                            Subject = message.Subject ?? string.Empty,
                            BodyMarkdown = body ?? string.Empty,
                            InReplyTo = message.InReplyTo,
                            References = message.References?.ToList() ?? new List<string>(),
                            IsReply = !string.IsNullOrWhiteSpace(message.InReplyTo),
                            IsSyncedToServer = true,
                            ServerUid = uid.Id,
                            ServerUidValidity = folder.UidValidity,
                            CreatedUtc = message.Date != default ? message.Date : DateTimeOffset.UtcNow,
                            UpdatedUtc = message.Date != default ? message.Date : DateTimeOffset.UtcNow
                        });
                    }
                    catch { }
                }
            }

            await client.DisconnectAsync(true, ct);
            return drafts;
        }

        public async Task<(bool Success, uint? NewUid, uint? UidValidity, string Message)> SaveServerDraftAsync(
            EmailAccount account,
            MailDraft draft,
            IProgress<string>? logger = null,
            CancellationToken ct = default)
        {
            if (!account.IsEnabled) return (false, null, null, "Account is disabled.");

            try
            {
                using var client = await ConnectAndAuthenticateAsync(account, 20000, logger, ct);
                var folder = await ResolveDraftsFolderAsync(client, ct);
                if (folder == null)
                {
                    await client.DisconnectAsync(true, ct);
                    return (false, null, null, "Server Drafts folder could not be resolved.");
                }

                await folder.OpenAsync(FolderAccess.ReadWrite, ct);

                var sendDraft = new SendMailDraft
                {
                    FromAccount = account,
                    To = draft.To,
                    Cc = draft.Cc,
                    Bcc = draft.Bcc,
                    Subject = draft.Subject,
                    BodyMarkdown = draft.BodyMarkdown,
                    InReplyTo = draft.InReplyTo,
                    References = draft.References ?? new List<string>(),
                    IsReply = draft.IsReply,
                    SendAsPlaintextOnly = draft.SendAsPlaintextOnly
                };

                MimeMessage mime = SmtpService.BuildMimeMessage(sendDraft, logger);
                mime.Headers.Replace("X-Kerkenez-Draft-Id", draft.Id);
                mime.Headers.Replace("X-Kerkenez-Draft-Origin", draft.Origin.ToString());

                UniqueId? appendedUid = await folder.AppendAsync(mime, MessageFlags.Draft | MessageFlags.Seen, ct);

                // Remove prior server copy if we are updating a synced draft
                if (draft.ServerUid.HasValue && draft.ServerUid.Value > 0 &&
                    (!draft.ServerUidValidity.HasValue || draft.ServerUidValidity.Value == folder.UidValidity))
                {
                    var oldUid = new UniqueId(draft.ServerUid.Value);
                    if (!appendedUid.HasValue || appendedUid.Value != oldUid)
                    {
                        try
                        {
                            await folder.AddFlagsAsync(oldUid, MessageFlags.Deleted, true, ct);
                            await folder.ExpungeAsync(new[] { oldUid }, ct);
                        }
                        catch { }
                    }
                }

                uint? resultUid = appendedUid?.Id;
                uint uidValidity = folder.UidValidity;
                await client.DisconnectAsync(true, ct);
                return (true, resultUid, uidValidity, "Saved draft to server Drafts folder.");
            }
            catch (Exception ex)
            {
                return (false, null, null, $"Server draft save failed: {ex.Message}");
            }
        }

        public async Task<(bool Success, string Message)> DeleteServerDraftAsync(
            EmailAccount account,
            uint serverUid,
            IProgress<string>? logger = null,
            CancellationToken ct = default)
        {
            if (serverUid == 0 || !account.IsEnabled) return (false, "Invalid server draft UID.");

            try
            {
                using var client = await ConnectAndAuthenticateAsync(account, 15000, logger, ct);
                var folder = await ResolveDraftsFolderAsync(client, ct);
                if (folder == null)
                {
                    await client.DisconnectAsync(true, ct);
                    return (false, "Server Drafts folder could not be resolved.");
                }

                await folder.OpenAsync(FolderAccess.ReadWrite, ct);
                var uid = new UniqueId(serverUid);
                await folder.AddFlagsAsync(uid, MessageFlags.Deleted, true, ct);
                await folder.ExpungeAsync(new[] { uid }, ct);
                await client.DisconnectAsync(true, ct);
                return (true, "Deleted server draft.");
            }
            catch (Exception ex)
            {
                return (false, $"Failed to delete server draft: {ex.Message}");
            }
        }
    }
}
