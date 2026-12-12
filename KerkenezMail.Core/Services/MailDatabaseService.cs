using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using Microsoft.Data.Sqlite;
using KerkenezMail.Models;

namespace KerkenezMail.Services
{
    public sealed record PendingReadMark(
        string AccountId,
        MailFolderType Folder,
        uint Uid,
        bool TargetIsRead,
        long QueuedUtcMs,
        int Attempts);

    /// <summary>
    /// Encrypted, multi-process-safe local SQLite mail database shared by the UI and background Tray Daemon.
    /// Designed for strict lazy loading: constructing this class performs zero disk I/O and zero SQLite initialization.
    /// Master keys are pulled transiently via MailDbKeyVaultService only during encrypted read/write operations.
    /// </summary>
    public sealed class MailDatabaseService
    {
        public const string ExternalChangeEventName = @"Local\KerkenezMail_MailDb_ChangedEvent";
        public const string TrayUnreadSyncEventName = @"Global\KerkenezMail_TrayDaemon_UnreadSyncEvent";
        private const int CurrentSchemaVersion = 4;
        private const int RotationBatchSize = 50;
        private const int MaxAgentActivityRows = 2000;
        private const int MaxSendRequestHistoryRows = 1000;

        private static readonly JsonSerializerOptions PayloadJsonOptions = new JsonSerializerOptions
        {
            WriteIndented = false,
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
        };

        private static volatile bool _sqliteLoaded;

        private readonly string _dbFilePath;
        private readonly string _rotationMutexName;
        private readonly MailDbKeyVaultService _keyVault;
        private readonly bool _isDaemonMode;
        private readonly object _initLock = new object();
        private bool _schemaInitialized;

        public MailDatabaseService(
            string? dbFilePath = null,
            MailDbKeyVaultService? keyVault = null,
            bool isDaemonMode = false)
        {
            _dbFilePath = string.IsNullOrWhiteSpace(dbFilePath)
                ? ConfigService.MailDatabaseFilePath
                : Path.GetFullPath(dbFilePath);

            byte[] pathHash = SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(_dbFilePath.ToUpperInvariant()));
            _rotationMutexName = $@"Local\KerkenezMail_DbRotation_{Convert.ToHexString(pathHash, 0, 8)}";

            _keyVault = keyVault ?? new MailDbKeyVaultService(
                Path.Combine(Path.GetDirectoryName(_dbFilePath) ?? ConfigService.AppDataFolder, "dbkey.dat"));

            _isDaemonMode = isDaemonMode;
        }

        public string DatabaseFilePath => _dbFilePath;
        public MailDbKeyVaultService KeyVault => _keyVault;

        public static void ReleaseNativePools()
        {
            if (!_sqliteLoaded) return;
            try
            {
                SqliteConnection.ClearAllPools();
            }
            catch { }
        }

        public static void SignalExternalChange()
        {
            try
            {
                if (EventWaitHandle.TryOpenExisting(ExternalChangeEventName, out var evt))
                {
                    using (evt)
                    {
                        evt.Set();
                    }
                }
            }
            catch { }
        }

        public static void SignalTrayUnreadSync()
        {
            try
            {
                if (EventWaitHandle.TryOpenExisting(TrayUnreadSyncEventName, out var evt))
                {
                    using (evt)
                    {
                        evt.Set();
                    }
                }
            }
            catch { }
        }

        public static bool IsWithinRetention(DateTimeOffset date, int retentionDays)
        {
            if (retentionDays <= 0) return true;
            return date.UtcDateTime >= DateTime.UtcNow.AddDays(-retentionDays);
        }

        private SqliteConnection OpenConnection()
        {
            string? dir = Path.GetDirectoryName(_dbFilePath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }

            _sqliteLoaded = true;

            var csb = new SqliteConnectionStringBuilder
            {
                DataSource = _dbFilePath,
                Mode = SqliteOpenMode.ReadWriteCreate,
                Cache = SqliteCacheMode.Private,
                Pooling = false,
                DefaultTimeout = 5
            };

            var conn = new SqliteConnection(csb.ToString());
            conn.Open();

            using (var cmd = conn.CreateCommand())
            {
                int cacheKb = _isDaemonMode ? -512 : -2048;
                cmd.CommandText = $@"
PRAGMA busy_timeout = 5000;
PRAGMA foreign_keys = ON;
PRAGMA secure_delete = ON;
PRAGMA temp_store = FILE;
PRAGMA cache_size = {cacheKb};
PRAGMA mmap_size = 0;";
                cmd.ExecuteNonQuery();
            }

            EnsureSchemaInitialized(conn);
            return conn;
        }

        private void EnsureSchemaInitialized(SqliteConnection conn)
        {
            if (_schemaInitialized) return;

            lock (_initLock)
            {
                if (_schemaInitialized) return;

                int userVersion;
                using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText = "PRAGMA user_version;";
                    object? res = cmd.ExecuteScalar();
                    userVersion = res != null && res != DBNull.Value ? Convert.ToInt32(res) : 0;
                }

                if (userVersion < 1)
                {
                    // PRAGMA auto_vacuum must be configured before any tables are created in a fresh DB.
                    using (var cmd = conn.CreateCommand())
                    {
                        cmd.CommandText = @"
PRAGMA auto_vacuum = INCREMENTAL;
PRAGMA journal_mode = WAL;
PRAGMA synchronous = NORMAL;
PRAGMA wal_autocheckpoint = 100;";
                        cmd.ExecuteNonQuery();
                    }

                    using var tx = conn.BeginTransaction();
                    using (var cmd = conn.CreateCommand())
                    {
                        cmd.Transaction = tx;
                        cmd.CommandText = @"
CREATE TABLE IF NOT EXISTS db_meta (
    key   TEXT PRIMARY KEY,
    value TEXT NOT NULL
);

CREATE TABLE IF NOT EXISTS emails (
    id                    INTEGER PRIMARY KEY AUTOINCREMENT,
    account_id            TEXT NOT NULL,
    folder                INTEGER NOT NULL,
    uid                   INTEGER NOT NULL,
    uid_validity          INTEGER NOT NULL DEFAULT 0,
    date_utc              INTEGER NOT NULL,
    is_read               INTEGER NOT NULL DEFAULT 0,
    is_archived           INTEGER NOT NULL DEFAULT 0,
    is_mailing_list       INTEGER NOT NULL DEFAULT 0,
    has_newsletter_footer INTEGER NOT NULL DEFAULT 0,
    priority              INTEGER NULL,
    summary_state         INTEGER NOT NULL DEFAULT 0,
    has_attachments       INTEGER NOT NULL DEFAULT 0,
    has_full_body         INTEGER NOT NULL DEFAULT 0,
    key_id                INTEGER NOT NULL,
    envelope_enc          BLOB NOT NULL,
    body_enc              BLOB NULL,
    cached_utc            INTEGER NOT NULL,
    notified_utc          INTEGER NULL,
    UNIQUE(account_id, folder, uid)
);

CREATE INDEX IF NOT EXISTS idx_emails_acc_folder_date
    ON emails(account_id, folder, date_utc DESC);
CREATE INDEX IF NOT EXISTS idx_emails_date_utc
    ON emails(date_utc);
CREATE INDEX IF NOT EXISTS idx_emails_key_id
    ON emails(key_id);
CREATE INDEX IF NOT EXISTS idx_emails_acc_folder_unread
    ON emails(account_id, folder, is_read);

CREATE TABLE IF NOT EXISTS folder_sync_state (
    account_id      TEXT NOT NULL,
    folder          INTEGER NOT NULL,
    uid_validity    INTEGER NOT NULL DEFAULT 0,
    last_synced_utc INTEGER NOT NULL,
    unread_count    INTEGER NOT NULL DEFAULT 0,
    PRIMARY KEY(account_id, folder)
);

INSERT OR IGNORE INTO db_meta(key, value) VALUES('schema_version', '1');
PRAGMA user_version = 1;";
                        cmd.ExecuteNonQuery();
                    }
                    tx.Commit();
                    userVersion = 1;
                }

                if (userVersion < 2)
                {
                    using var tx = conn.BeginTransaction();
                    using (var cmd = conn.CreateCommand())
                    {
                        cmd.Transaction = tx;
                        cmd.CommandText = @"
CREATE TABLE IF NOT EXISTS drafts (
    id                TEXT PRIMARY KEY,
    account_id        TEXT NOT NULL,
    origin            INTEGER NOT NULL DEFAULT 0,
    is_synced_server  INTEGER NOT NULL DEFAULT 0,
    server_uid        INTEGER NULL,
    server_uid_validity INTEGER NULL,
    created_utc       INTEGER NOT NULL,
    updated_utc       INTEGER NOT NULL,
    key_id            INTEGER NOT NULL,
    payload_enc       BLOB NOT NULL
);

CREATE INDEX IF NOT EXISTS idx_drafts_updated
    ON drafts(updated_utc DESC);
CREATE INDEX IF NOT EXISTS idx_drafts_account
    ON drafts(account_id);
CREATE INDEX IF NOT EXISTS idx_drafts_key_id
    ON drafts(key_id);

CREATE TABLE IF NOT EXISTS agent_activity (
    id            INTEGER PRIMARY KEY AUTOINCREMENT,
    timestamp_utc INTEGER NOT NULL,
    source        TEXT NOT NULL,
    action        TEXT NOT NULL,
    account_email TEXT NULL,
    outcome       TEXT NOT NULL,
    summary       TEXT NOT NULL
);

CREATE INDEX IF NOT EXISTS idx_agent_activity_ts
    ON agent_activity(timestamp_utc DESC);

INSERT OR REPLACE INTO db_meta(key, value) VALUES('schema_version', '2');
PRAGMA user_version = 2;";
                        cmd.ExecuteNonQuery();
                    }
                    tx.Commit();
                    userVersion = 2;
                }

                if (userVersion < 3)
                {
                    using var tx = conn.BeginTransaction();
                    using (var cmd = conn.CreateCommand())
                    {
                        cmd.Transaction = tx;
                        cmd.CommandText = @"
CREATE TABLE IF NOT EXISTS send_requests (
    id                        TEXT PRIMARY KEY,
    account_id                TEXT NOT NULL,
    source                    TEXT NOT NULL,
    status                    INTEGER NOT NULL,
    requires_ext_att_approval INTEGER NOT NULL DEFAULT 0,
    recipient_count           INTEGER NOT NULL DEFAULT 0,
    created_utc               INTEGER NOT NULL,
    expires_utc               INTEGER NOT NULL,
    resolved_utc              INTEGER NULL,
    draft_id                  TEXT NULL,
    result_message            TEXT NULL,
    key_id                    INTEGER NOT NULL,
    payload_enc               BLOB NOT NULL
);

CREATE INDEX IF NOT EXISTS idx_send_requests_status_created
    ON send_requests(status, created_utc ASC);
CREATE INDEX IF NOT EXISTS idx_send_requests_created
    ON send_requests(created_utc DESC);
CREATE INDEX IF NOT EXISTS idx_send_requests_key_id
    ON send_requests(key_id);

INSERT OR REPLACE INTO db_meta(key, value) VALUES('schema_version', '3');
PRAGMA user_version = 3;";
                        cmd.ExecuteNonQuery();
                    }
                    tx.Commit();
                    userVersion = 3;
                }

                if (userVersion < 4)
                {
                    using var tx = conn.BeginTransaction();
                    using (var cmd = conn.CreateCommand())
                    {
                        cmd.Transaction = tx;
                        cmd.CommandText = @"
CREATE TABLE IF NOT EXISTS pending_read_marks (
    account_id     TEXT NOT NULL,
    folder         INTEGER NOT NULL,
    uid            INTEGER NOT NULL,
    target_is_read INTEGER NOT NULL DEFAULT 1,
    queued_utc     INTEGER NOT NULL,
    attempts       INTEGER NOT NULL DEFAULT 0,
    PRIMARY KEY(account_id, folder, uid)
);

CREATE INDEX IF NOT EXISTS idx_pending_read_marks_queued
    ON pending_read_marks(queued_utc ASC);

INSERT OR REPLACE INTO db_meta(key, value) VALUES('schema_version', '4');
PRAGMA user_version = 4;";
                        cmd.ExecuteNonQuery();
                    }
                    tx.Commit();
                }

                _schemaInitialized = true;
            }
        }

        private T ExecuteWithRetry<T>(Func<T> action)
        {
            for (int attempt = 0; attempt < 5; attempt++)
            {
                try
                {
                    return action();
                }
                catch (SqliteException ex) when (ex.SqliteErrorCode == 5 || ex.SqliteErrorCode == 6)
                {
                    if (attempt == 4) throw;
                    Thread.Sleep(Random.Shared.Next(30, 180));
                }
                catch (SqliteException ex) when (ex.SqliteErrorCode == 11 || ex.SqliteErrorCode == 26)
                {
                    HandleCorruption(ex);
                    if (attempt == 4) throw;
                }
            }

            return action();
        }

        private void ExecuteWithRetry(Action action)
        {
            ExecuteWithRetry<object?>(() =>
            {
                action();
                return null;
            });
        }

        private void HandleCorruption(SqliteException ex)
        {
            Debug.WriteLine($"[MailDatabaseService] Database corruption detected (code {ex.SqliteErrorCode}): {ex.Message}. Rebuilding...");
            lock (_initLock)
            {
                _schemaInitialized = false;
                ReleaseNativePools();
                TryDeleteFile(_dbFilePath);
                TryDeleteFile(_dbFilePath + "-wal");
                TryDeleteFile(_dbFilePath + "-shm");
            }
        }

        private static void TryDeleteFile(string path)
        {
            try
            {
                if (File.Exists(path)) File.Delete(path);
            }
            catch { }
        }

        public List<EmailItem> LoadFolderHeaders(
            MailFolderType folder,
            IReadOnlyList<EmailAccount> enabledAccounts,
            int retentionDays,
            bool onlyUnread = false)
        {
            var result = new List<EmailItem>();
            if (enabledAccounts == null || enabledAccounts.Count == 0 || !File.Exists(_dbFilePath))
            {
                return result;
            }

            var accountLookup = enabledAccounts
                .Where(a => !string.IsNullOrWhiteSpace(a.Id))
                .ToDictionary(a => a.Id, StringComparer.OrdinalIgnoreCase);

            if (accountLookup.Count == 0) return result;

            return ExecuteWithRetry(() =>
            {
                result.Clear();
                var badRowIds = new List<long>();

                using var lease = _keyVault.AcquireKeyLease(createIfMissing: false);
                if (!lease.HasKeys) return result;

                using var conn = OpenConnection();
                using var cmd = conn.CreateCommand();

                var paramNames = new List<string>();
                int idx = 0;
                foreach (var accId in accountLookup.Keys)
                {
                    string p = $"@acc{idx++}";
                    paramNames.Add(p);
                    cmd.Parameters.AddWithValue(p, accId);
                }

                string sql = $@"
SELECT id, account_id, folder, uid, uid_validity, date_utc, is_read, is_archived,
       is_mailing_list, has_newsletter_footer, priority, summary_state,
       has_attachments, has_full_body, envelope_enc
FROM emails
WHERE folder = @folder AND account_id IN ({string.Join(",", paramNames)})";

                if (onlyUnread)
                {
                    sql += " AND is_read = 0";
                }

                if (retentionDays > 0)
                {
                    long cutoffMs = DateTimeOffset.UtcNow.AddDays(-retentionDays).ToUnixTimeMilliseconds();
                    sql += " AND date_utc >= @cutoff";
                    cmd.Parameters.AddWithValue("@cutoff", cutoffMs);
                }

                sql += " ORDER BY date_utc DESC;";

                cmd.CommandText = sql;
                cmd.Parameters.AddWithValue("@folder", (int)folder);

                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    long rowId = reader.GetInt64(0);
                    string accountId = reader.GetString(1);
                    uint uid = unchecked((uint)reader.GetInt64(3));
                    uint uidValidity = unchecked((uint)reader.GetInt64(4));
                    long dateUtcMs = reader.GetInt64(5);
                    bool isRead = reader.GetInt64(6) != 0;
                    bool isArchived = reader.GetInt64(7) != 0;
                    bool isMailingList = reader.GetInt64(8) != 0;
                    bool hasNewsletterFooter = reader.GetInt64(9) != 0;
                    int? priority = reader.IsDBNull(10) ? null : reader.GetInt32(10);
                    var summaryState = (SummaryState)reader.GetInt32(11);
                    bool hasFullBody = reader.GetInt64(13) != 0;
                    byte[] envBlob = (byte[])reader[14];

                    string aad = MailDbCrypto.BuildAad(accountId, folder, uid, "env");
                    if (!MailDbCrypto.TryDecrypt(envBlob, lease, aad, out byte[] envJsonBytes, out _))
                    {
                        badRowIds.Add(rowId);
                        continue;
                    }

                    EncryptedEnvelopePayload? payload = null;
                    try
                    {
                        payload = JsonSerializer.Deserialize<EncryptedEnvelopePayload>(envJsonBytes, PayloadJsonOptions);
                    }
                    catch
                    {
                        badRowIds.Add(rowId);
                        continue;
                    }
                    finally
                    {
                        CryptographicOperations.ZeroMemory(envJsonBytes);
                    }

                    if (payload == null)
                    {
                        badRowIds.Add(rowId);
                        continue;
                    }

                    accountLookup.TryGetValue(accountId, out var acc);
                    var offset = TimeSpan.FromMinutes(payload.DateOffsetMinutes);
                    var date = DateTimeOffset.FromUnixTimeMilliseconds(dateUtcMs).ToOffset(offset);

                    var item = new EmailItem
                    {
                        Id = $"{accountId}:{(int)folder}:{uid}",
                        DbRowId = rowId,
                        AccountId = accountId,
                        UniqueId = uid,
                        UidValidity = uidValidity,
                        AccountName = acc?.Name ?? payload.AccountName,
                        AccountEmail = acc?.Email ?? payload.AccountEmail,
                        Subject = payload.Subject,
                        Sender = payload.Sender,
                        Date = date,
                        MessageId = payload.MessageId,
                        InReplyTo = payload.InReplyTo,
                        References = payload.References ?? new List<string>(),
                        Summary = payload.Summary ?? string.Empty,
                        ErrorMessage = payload.ErrorMessage,
                        Attachments = payload.Attachments ?? new List<EmailAttachmentInfo>(),
                        IsRead = isRead,
                        IsArchived = isArchived,
                        Folder = folder,
                        Priority = priority,
                        Status = summaryState,
                        IsMailingList = isMailingList,
                        HasNewsletterFooter = hasNewsletterFooter,
                        IsBodyLoaded = false
                    };

                    if (item.Status == SummaryState.Summarizing)
                    {
                        item.Status = SummaryState.Pending;
                    }

                    // Keep track of whether body exists on disk while staying unloaded in memory
                    _ = hasFullBody;
                    result.Add(item);
                }

                reader.Close();

                if (badRowIds.Count > 0)
                {
                    DeleteRowsByIds(conn, badRowIds);
                }

                return result;
            });
        }

        public bool LoadEmailBody(EmailItem email)
        {
            if (email == null) return false;
            if (email.IsBodyLoaded) return true;
            if (string.IsNullOrWhiteSpace(email.AccountId) || email.UniqueId == 0 || !File.Exists(_dbFilePath))
            {
                return false;
            }

            return ExecuteWithRetry(() =>
            {
                using var lease = _keyVault.AcquireKeyLease(createIfMissing: false);
                if (!lease.HasKeys) return false;

                using var conn = OpenConnection();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = @"
SELECT id, body_enc
FROM emails
WHERE account_id = @acc AND folder = @folder AND uid = @uid
LIMIT 1;";
                cmd.Parameters.AddWithValue("@acc", email.AccountId);
                cmd.Parameters.AddWithValue("@folder", (int)email.Folder);
                cmd.Parameters.AddWithValue("@uid", (long)email.UniqueId);

                using var reader = cmd.ExecuteReader();
                if (!reader.Read() || reader.IsDBNull(1))
                {
                    return false;
                }

                long rowId = reader.GetInt64(0);
                byte[] bodyBlob = (byte[])reader[1];
                reader.Close();

                string aad = MailDbCrypto.BuildAad(email.AccountId, email.Folder, email.UniqueId, "body");
                if (!MailDbCrypto.TryDecrypt(bodyBlob, lease, aad, out byte[] bodyJsonBytes, out _))
                {
                    // Tampered or unreadable body blob: clear body_enc so next sync can re-fetch cleanly
                    using var healCmd = conn.CreateCommand();
                    healCmd.CommandText = "UPDATE emails SET body_enc = NULL, has_full_body = 0 WHERE id = @id;";
                    healCmd.Parameters.AddWithValue("@id", rowId);
                    healCmd.ExecuteNonQuery();
                    return false;
                }

                EncryptedBodyPayload? bodyPayload = null;
                try
                {
                    bodyPayload = JsonSerializer.Deserialize<EncryptedBodyPayload>(bodyJsonBytes, PayloadJsonOptions);
                }
                catch
                {
                    return false;
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(bodyJsonBytes);
                }

                if (bodyPayload == null) return false;

                email.DbRowId = rowId;
                email.RawBody = bodyPayload.RawBody ?? string.Empty;
                email.HtmlBody = bodyPayload.HtmlBody;
                email.CleanBody = bodyPayload.CleanBody ?? string.Empty;
                email.DisplayBody = bodyPayload.DisplayBody ?? string.Empty;
                email.DisplayRtf = bodyPayload.DisplayRtf;
                email.ExtractedLinks = bodyPayload.ExtractedLinks ?? new List<EmailLink>();
                email.IsBodyLoaded = true;
                return true;
            });
        }

        /// <summary>
        /// Reads lightweight UID/read/notification/body flags without touching the key vault.
        /// </summary>
        public Dictionary<uint, CachedUidState> GetFolderUidStates(string accountId, MailFolderType folder)
        {
            var dict = new Dictionary<uint, CachedUidState>();
            if (string.IsNullOrWhiteSpace(accountId) || !File.Exists(_dbFilePath))
            {
                return dict;
            }

            return ExecuteWithRetry(() =>
            {
                dict.Clear();
                using var conn = OpenConnection();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = @"
SELECT uid, is_read, has_full_body, notified_utc, summary_state
FROM emails
WHERE account_id = @acc AND folder = @folder;";
                cmd.Parameters.AddWithValue("@acc", accountId);
                cmd.Parameters.AddWithValue("@folder", (int)folder);

                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    uint uid = unchecked((uint)reader.GetInt64(0));
                    dict[uid] = new CachedUidState
                    {
                        UniqueId = uid,
                        IsRead = reader.GetInt64(1) != 0,
                        HasFullBody = reader.GetInt64(2) != 0,
                        WasNotified = !reader.IsDBNull(3),
                        HasCompletedSummary = reader.GetInt32(4) == (int)SummaryState.Completed
                    };
                }

                return dict;
            });
        }

        public uint GetStoredUidValidity(string accountId, MailFolderType folder)
        {
            if (string.IsNullOrWhiteSpace(accountId) || !File.Exists(_dbFilePath))
            {
                return 0;
            }

            return ExecuteWithRetry(() =>
            {
                using var conn = OpenConnection();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = @"
SELECT uid_validity
FROM folder_sync_state
WHERE account_id = @acc AND folder = @folder;";
                cmd.Parameters.AddWithValue("@acc", accountId);
                cmd.Parameters.AddWithValue("@folder", (int)folder);

                object? res = cmd.ExecuteScalar();
                return res != null && res != DBNull.Value ? unchecked((uint)Convert.ToInt64(res)) : 0u;
            });
        }

        public MailDbUpsertResult UpsertEmail(
            EmailItem email,
            int retentionDays,
            bool markNotified = false,
            bool preserveExistingSummary = true)
        {
            if (email == null)
            {
                return new MailDbUpsertResult { SkippedInvalidCount = 1 };
            }
            return UpsertEmailsBatch(new[] { email }, retentionDays, markNotified, preserveExistingSummary);
        }

        public MailDbUpsertResult UpsertEmailsBatch(
            IEnumerable<EmailItem> emails,
            int retentionDays,
            bool markNotified = false,
            bool preserveExistingSummary = true)
        {
            if (emails == null) return default;

            var validList = new List<EmailItem>();
            int skippedInvalid = 0;
            int skippedByRetention = 0;

            foreach (var e in emails)
            {
                if (e == null || string.IsNullOrWhiteSpace(e.AccountId) || e.UniqueId == 0)
                {
                    skippedInvalid++;
                    continue;
                }
                if (!IsWithinRetention(e.Date, retentionDays))
                {
                    skippedByRetention++;
                    continue;
                }
                validList.Add(e);
            }

            if (validList.Count == 0)
            {
                return new MailDbUpsertResult
                {
                    StoredCount = 0,
                    SkippedByRetentionCount = skippedByRetention,
                    SkippedInvalidCount = skippedInvalid
                };
            }

            ExecuteWithRetry(() =>
            {
                using var conn = OpenConnection();
                using var tx = conn.BeginTransaction(deferred: false);
                using var lease = _keyVault.AcquireKeyLease(createIfMissing: true);

                long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

                foreach (var email in validList)
                {
                    if (preserveExistingSummary)
                    {
                        PreserveExistingSummaryIfNeeded(conn, tx, lease, email);
                        PreserveExistingHtmlBodyIfNeeded(conn, tx, lease, email);
                    }

                    int rowKeyId = lease.ActiveKeyId;
                    byte[] envBlob = EncryptEnvelope(email, lease);
                    byte[]? bodyBlob = email.IsBodyLoaded ? EncryptBody(email, lease) : null;

                    if (bodyBlob == null)
                    {
                        // If keeping an existing body_enc from an older key, keep key_id aligned so key rotation inspects it.
                        int? existingBodyKeyId = GetExistingBodyKeyId(conn, tx, email.AccountId, email.Folder, email.UniqueId);
                        if (existingBodyKeyId.HasValue && existingBodyKeyId.Value != rowKeyId)
                        {
                            rowKeyId = existingBodyKeyId.Value;
                        }
                    }

                    using var cmd = conn.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText = @"
INSERT INTO emails (
    account_id, folder, uid, uid_validity, date_utc,
    is_read, is_archived, is_mailing_list, has_newsletter_footer,
    priority, summary_state, has_attachments, has_full_body,
    key_id, envelope_enc, body_enc, cached_utc, notified_utc
)
VALUES (
    @acc, @folder, @uid, @uid_val, @date_utc,
    @is_read, @is_archived, @is_ml, @has_nl,
    @priority, @sum_state, @has_att, @has_body,
    @key_id, @env_enc, @body_enc, @cached_utc, @notified_utc
)
ON CONFLICT(account_id, folder, uid) DO UPDATE SET
    uid_validity          = CASE WHEN excluded.uid_validity > 0 THEN excluded.uid_validity ELSE emails.uid_validity END,
    date_utc              = excluded.date_utc,
    is_read               = excluded.is_read,
    is_archived           = CASE WHEN excluded.is_archived = 1 THEN 1 ELSE emails.is_archived END,
    is_mailing_list       = excluded.is_mailing_list,
    has_newsletter_footer = excluded.has_newsletter_footer,
    priority              = excluded.priority,
    summary_state         = excluded.summary_state,
    has_attachments       = excluded.has_attachments,
    has_full_body         = CASE WHEN excluded.has_full_body = 1 THEN 1 ELSE emails.has_full_body END,
    key_id                = excluded.key_id,
    envelope_enc          = excluded.envelope_enc,
    body_enc              = CASE WHEN excluded.has_full_body = 1 THEN excluded.body_enc ELSE emails.body_enc END,
    cached_utc            = excluded.cached_utc,
    notified_utc          = COALESCE(emails.notified_utc, excluded.notified_utc);";

                    cmd.Parameters.AddWithValue("@acc", email.AccountId);
                    cmd.Parameters.AddWithValue("@folder", (int)email.Folder);
                    cmd.Parameters.AddWithValue("@uid", (long)email.UniqueId);
                    cmd.Parameters.AddWithValue("@uid_val", (long)email.UidValidity);
                    cmd.Parameters.AddWithValue("@date_utc", email.Date.ToUnixTimeMilliseconds());
                    cmd.Parameters.AddWithValue("@is_read", email.IsRead ? 1 : 0);
                    cmd.Parameters.AddWithValue("@is_archived", email.IsArchived ? 1 : 0);
                    cmd.Parameters.AddWithValue("@is_ml", email.IsMailingList ? 1 : 0);
                    cmd.Parameters.AddWithValue("@has_nl", email.HasNewsletterFooter ? 1 : 0);
                    cmd.Parameters.AddWithValue("@priority", email.Priority.HasValue ? email.Priority.Value : DBNull.Value);
                    cmd.Parameters.AddWithValue("@sum_state", (int)(email.Status == SummaryState.Summarizing ? SummaryState.Pending : email.Status));
                    cmd.Parameters.AddWithValue("@has_att", email.HasAttachments ? 1 : 0);
                    cmd.Parameters.AddWithValue("@has_body", bodyBlob != null ? 1 : 0);
                    cmd.Parameters.AddWithValue("@key_id", rowKeyId);
                    cmd.Parameters.AddWithValue("@env_enc", envBlob);
                    cmd.Parameters.AddWithValue("@body_enc", (object?)bodyBlob ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("@cached_utc", nowMs);
                    cmd.Parameters.AddWithValue("@notified_utc", markNotified ? nowMs : DBNull.Value);

                    cmd.ExecuteNonQuery();
                }

                tx.Commit();
            });

            return new MailDbUpsertResult
            {
                StoredCount = validList.Count,
                SkippedByRetentionCount = skippedByRetention,
                SkippedInvalidCount = skippedInvalid
            };
        }

        public void UpdateEmailSummary(EmailItem email)
        {
            if (email == null || string.IsNullOrWhiteSpace(email.AccountId) || email.UniqueId == 0 || !File.Exists(_dbFilePath))
            {
                return;
            }

            ExecuteWithRetry(() =>
            {
                using var conn = OpenConnection();
                using var tx = conn.BeginTransaction(deferred: false);
                using var lease = _keyVault.AcquireKeyLease(createIfMissing: false);
                if (!lease.HasKeys) return;

                byte[] envBlob = EncryptEnvelope(email, lease);
                int rowKeyId = lease.ActiveKeyId;
                int? existingBodyKeyId = GetExistingBodyKeyId(conn, tx, email.AccountId, email.Folder, email.UniqueId);
                if (existingBodyKeyId.HasValue && existingBodyKeyId.Value != rowKeyId)
                {
                    rowKeyId = existingBodyKeyId.Value;
                }

                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = @"
UPDATE emails
SET priority = @priority,
    summary_state = @sum_state,
    key_id = @key_id,
    envelope_enc = @env_enc
WHERE account_id = @acc AND folder = @folder AND uid = @uid;";
                cmd.Parameters.AddWithValue("@priority", email.Priority.HasValue ? email.Priority.Value : DBNull.Value);
                cmd.Parameters.AddWithValue("@sum_state", (int)email.Status);
                cmd.Parameters.AddWithValue("@key_id", rowKeyId);
                cmd.Parameters.AddWithValue("@env_enc", envBlob);
                cmd.Parameters.AddWithValue("@acc", email.AccountId);
                cmd.Parameters.AddWithValue("@folder", (int)email.Folder);
                cmd.Parameters.AddWithValue("@uid", (long)email.UniqueId);
                cmd.ExecuteNonQuery();

                tx.Commit();
            });
        }

        public void UpdateEmailHtmlBody(EmailItem email)
        {
            if (email == null || string.IsNullOrWhiteSpace(email.AccountId) || email.UniqueId == 0 || !File.Exists(_dbFilePath))
            {
                return;
            }

            ExecuteWithRetry(() =>
            {
                using var conn = OpenConnection();
                using var tx = conn.BeginTransaction(deferred: false);
                using var lease = _keyVault.AcquireKeyLease(createIfMissing: false);
                if (!lease.HasKeys) return;

                byte[] bodyBlob = EncryptBody(email, lease);
                int rowKeyId = lease.ActiveKeyId;
                int? existingEnvKeyId = GetExistingEnvelopeKeyId(conn, tx, email.AccountId, email.Folder, email.UniqueId);
                if (existingEnvKeyId.HasValue && existingEnvKeyId.Value != rowKeyId)
                {
                    rowKeyId = existingEnvKeyId.Value;
                }

                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = @"
UPDATE emails
SET has_full_body = 1,
    key_id = @key_id,
    body_enc = @body_enc
WHERE account_id = @acc AND folder = @folder AND uid = @uid;";
                cmd.Parameters.AddWithValue("@key_id", rowKeyId);
                cmd.Parameters.AddWithValue("@body_enc", bodyBlob);
                cmd.Parameters.AddWithValue("@acc", email.AccountId);
                cmd.Parameters.AddWithValue("@folder", (int)email.Folder);
                cmd.Parameters.AddWithValue("@uid", (long)email.UniqueId);
                cmd.ExecuteNonQuery();

                tx.Commit();
            });
        }

        /// <summary>
        /// Synchronizes UIDVALIDITY resets, server-side deletions, and read/unread flags without pulling encryption keys.
        /// Returns true if a UIDVALIDITY change occurred and cached rows for the folder were wiped.
        /// </summary>
        public bool SyncFolderFlagsAndDeletions(
            string accountId,
            MailFolderType folder,
            uint uidValidity,
            IReadOnlyCollection<uint>? allServerUids,
            IReadOnlyDictionary<uint, bool>? readFlagUpdates,
            int unreadCount,
            bool markMissingUnreadAsRead = false)
        {
            return SyncFolderFlagsAndDeletions(
                accountId,
                folder,
                uidValidity,
                allServerUids,
                readFlagUpdates,
                unreadCount,
                out _,
                out _,
                markMissingUnreadAsRead);
        }

        /// <summary>
        /// Synchronizes UIDVALIDITY resets, server-side deletions, and read/unread flags without pulling encryption keys,
        /// reporting deleted and flag-updated counts.
        /// </summary>
        public bool SyncFolderFlagsAndDeletions(
            string accountId,
            MailFolderType folder,
            uint uidValidity,
            IReadOnlyCollection<uint>? allServerUids,
            IReadOnlyDictionary<uint, bool>? readFlagUpdates,
            int unreadCount,
            out int deletedFromDbCount,
            out int flagsUpdatedCount,
            bool markMissingUnreadAsRead = false)
        {
            deletedFromDbCount = 0;
            flagsUpdatedCount = 0;
            if (string.IsNullOrWhiteSpace(accountId)) return false;

            int deletedLocal = 0;
            int flagsLocal = 0;

            bool resetResult = ExecuteWithRetry(() =>
            {
                deletedLocal = 0;
                flagsLocal = 0;

                using var conn = OpenConnection();
                using var tx = conn.BeginTransaction();

                uint storedValidity = 0;
                using (var checkCmd = conn.CreateCommand())
                {
                    checkCmd.Transaction = tx;
                    checkCmd.CommandText = "SELECT uid_validity FROM folder_sync_state WHERE account_id = @acc AND folder = @folder;";
                    checkCmd.Parameters.AddWithValue("@acc", accountId);
                    checkCmd.Parameters.AddWithValue("@folder", (int)folder);
                    object? res = checkCmd.ExecuteScalar();
                    if (res != null && res != DBNull.Value)
                    {
                        storedValidity = unchecked((uint)Convert.ToInt64(res));
                    }
                }

                bool uidValidityReset = uidValidity > 0 && storedValidity > 0 && storedValidity != uidValidity;
                if (uidValidityReset)
                {
                    using var wipeCmd = conn.CreateCommand();
                    wipeCmd.Transaction = tx;
                    wipeCmd.CommandText = "DELETE FROM emails WHERE account_id = @acc AND folder = @folder;";
                    wipeCmd.Parameters.AddWithValue("@acc", accountId);
                    wipeCmd.Parameters.AddWithValue("@folder", (int)folder);
                    deletedLocal += wipeCmd.ExecuteNonQuery();
                }
                else
                {
                    // Remove cached emails no longer present on the IMAP server
                    if (allServerUids != null)
                    {
                        var serverSet = allServerUids is HashSet<uint> hs ? hs : new HashSet<uint>(allServerUids);
                        var cachedUids = new List<uint>();

                        using (var selCmd = conn.CreateCommand())
                        {
                            selCmd.Transaction = tx;
                            selCmd.CommandText = "SELECT uid FROM emails WHERE account_id = @acc AND folder = @folder;";
                            selCmd.Parameters.AddWithValue("@acc", accountId);
                            selCmd.Parameters.AddWithValue("@folder", (int)folder);
                            using var r = selCmd.ExecuteReader();
                            while (r.Read())
                            {
                                cachedUids.Add(unchecked((uint)r.GetInt64(0)));
                            }
                        }

                        var deletedUids = cachedUids.Where(u => !serverSet.Contains(u)).ToList();
                        if (deletedUids.Count > 0)
                        {
                            deletedLocal += DeleteUidsInternal(conn, tx, accountId, folder, deletedUids);
                        }
                    }

                    // Apply explicit read/unread flag updates
                    if (readFlagUpdates != null && readFlagUpdates.Count > 0)
                    {
                        using var updCmd = conn.CreateCommand();
                        updCmd.Transaction = tx;
                        updCmd.CommandText = @"
UPDATE emails
SET is_read = @is_read
WHERE account_id = @acc AND folder = @folder AND uid = @uid AND is_read != @is_read;";
                        var pRead = updCmd.Parameters.Add("@is_read", SqliteType.Integer);
                        var pAcc = updCmd.Parameters.Add("@acc", SqliteType.Text);
                        var pFolder = updCmd.Parameters.Add("@folder", SqliteType.Integer);
                        var pUid = updCmd.Parameters.Add("@uid", SqliteType.Integer);
                        pAcc.Value = accountId;
                        pFolder.Value = (int)folder;

                        foreach (var kvp in readFlagUpdates)
                        {
                            pRead.Value = kvp.Value ? 1 : 0;
                            pUid.Value = (long)kvp.Key;
                            flagsLocal += updCmd.ExecuteNonQuery();
                        }
                    }

                    // For daemon unread-only polling: any cached unread email NOT in server unread set is now read
                    if (markMissingUnreadAsRead && readFlagUpdates != null)
                    {
                        var cachedUnreadUids = new List<uint>();
                        using (var unreadCmd = conn.CreateCommand())
                        {
                            unreadCmd.Transaction = tx;
                            unreadCmd.CommandText = @"
SELECT uid FROM emails
WHERE account_id = @acc AND folder = @folder AND is_read = 0;";
                            unreadCmd.Parameters.AddWithValue("@acc", accountId);
                            unreadCmd.Parameters.AddWithValue("@folder", (int)folder);
                            using var r = unreadCmd.ExecuteReader();
                            while (r.Read())
                            {
                                cachedUnreadUids.Add(unchecked((uint)r.GetInt64(0)));
                            }
                        }

                        var becameRead = cachedUnreadUids
                            .Where(u => !readFlagUpdates.TryGetValue(u, out bool isRead) || isRead)
                            .ToList();

                        if (becameRead.Count > 0)
                        {
                            using var markCmd = conn.CreateCommand();
                            markCmd.Transaction = tx;
                            markCmd.CommandText = @"
UPDATE emails
SET is_read = 1
WHERE account_id = @acc AND folder = @folder AND uid = @uid;";
                            markCmd.Parameters.AddWithValue("@acc", accountId);
                            markCmd.Parameters.AddWithValue("@folder", (int)folder);
                            var pUid = markCmd.Parameters.Add("@uid", SqliteType.Integer);
                            foreach (uint uid in becameRead)
                            {
                                pUid.Value = (long)uid;
                                flagsLocal += markCmd.ExecuteNonQuery();
                            }
                        }
                    }
                }

                // Upsert folder_sync_state
                using (var stateCmd = conn.CreateCommand())
                {
                    stateCmd.Transaction = tx;
                    stateCmd.CommandText = @"
INSERT INTO folder_sync_state(account_id, folder, uid_validity, last_synced_utc, unread_count)
VALUES(@acc, @folder, @uid_val, @synced_utc, @unread_cnt)
ON CONFLICT(account_id, folder) DO UPDATE SET
    uid_validity    = CASE WHEN excluded.uid_validity > 0 THEN excluded.uid_validity ELSE folder_sync_state.uid_validity END,
    last_synced_utc = excluded.last_synced_utc,
    unread_count    = excluded.unread_count;";
                    stateCmd.Parameters.AddWithValue("@acc", accountId);
                    stateCmd.Parameters.AddWithValue("@folder", (int)folder);
                    stateCmd.Parameters.AddWithValue("@uid_val", (long)(uidValidity > 0 ? uidValidity : storedValidity));
                    stateCmd.Parameters.AddWithValue("@synced_utc", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                    stateCmd.Parameters.AddWithValue("@unread_cnt", Math.Max(0, unreadCount));
                    stateCmd.ExecuteNonQuery();
                }

                tx.Commit();
                return uidValidityReset;
            });

            deletedFromDbCount = deletedLocal;
            flagsUpdatedCount = flagsLocal;
            return resetResult;
        }

        public void MarkUidsNotified(string accountId, MailFolderType folder, IEnumerable<uint> uids)
        {
            if (string.IsNullOrWhiteSpace(accountId) || uids == null || !File.Exists(_dbFilePath)) return;
            var uidList = uids.Where(u => u > 0).Distinct().ToList();
            if (uidList.Count == 0) return;

            ExecuteWithRetry(() =>
            {
                using var conn = OpenConnection();
                using var tx = conn.BeginTransaction();
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = @"
UPDATE emails
SET notified_utc = COALESCE(notified_utc, @now_utc)
WHERE account_id = @acc AND folder = @folder AND uid = @uid;";
                cmd.Parameters.AddWithValue("@now_utc", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                cmd.Parameters.AddWithValue("@acc", accountId);
                cmd.Parameters.AddWithValue("@folder", (int)folder);
                var pUid = cmd.Parameters.Add("@uid", SqliteType.Integer);

                foreach (uint uid in uidList)
                {
                    pUid.Value = (long)uid;
                    cmd.ExecuteNonQuery();
                }

                tx.Commit();
            });
        }

        public void DeleteEmails(string accountId, MailFolderType folder, IEnumerable<uint> uids)
        {
            if (string.IsNullOrWhiteSpace(accountId) || uids == null || !File.Exists(_dbFilePath)) return;
            var uidList = uids.Where(u => u > 0).Distinct().ToList();
            if (uidList.Count == 0) return;

            ExecuteWithRetry(() =>
            {
                using var conn = OpenConnection();
                using var tx = conn.BeginTransaction();
                DeleteUidsInternal(conn, tx, accountId, folder, uidList);
                RecalculateFolderUnreadCountInternal(conn, tx, accountId, folder);
                tx.Commit();
            });
        }

        public void MarkEmailsArchived(string accountId, MailFolderType folder, IEnumerable<uint> uids)
        {
            if (string.IsNullOrWhiteSpace(accountId) || uids == null || !File.Exists(_dbFilePath)) return;
            var uidList = uids.Where(u => u > 0).Distinct().ToList();
            if (uidList.Count == 0) return;

            ExecuteWithRetry(() =>
            {
                using var conn = OpenConnection();
                using var tx = conn.BeginTransaction();
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = @"
UPDATE emails
SET is_archived = 1
WHERE account_id = @acc AND folder = @folder AND uid = @uid;";
                cmd.Parameters.AddWithValue("@acc", accountId);
                cmd.Parameters.AddWithValue("@folder", (int)folder);
                var pUid = cmd.Parameters.Add("@uid", SqliteType.Integer);

                foreach (uint uid in uidList)
                {
                    pUid.Value = (long)uid;
                    cmd.ExecuteNonQuery();
                }

                tx.Commit();
            });
        }

        public void DeleteAccountData(string accountId)
        {
            if (string.IsNullOrWhiteSpace(accountId) || !File.Exists(_dbFilePath)) return;

            ExecuteWithRetry(() =>
            {
                using var conn = OpenConnection();
                using (var tx = conn.BeginTransaction())
                {
                    using (var cmd1 = conn.CreateCommand())
                    {
                        cmd1.Transaction = tx;
                        cmd1.CommandText = "DELETE FROM emails WHERE account_id = @acc;";
                        cmd1.Parameters.AddWithValue("@acc", accountId);
                        cmd1.ExecuteNonQuery();
                    }

                    using (var cmd2 = conn.CreateCommand())
                    {
                        cmd2.Transaction = tx;
                        cmd2.CommandText = "DELETE FROM folder_sync_state WHERE account_id = @acc;";
                        cmd2.Parameters.AddWithValue("@acc", accountId);
                        cmd2.ExecuteNonQuery();
                    }

                    using (var cmd3 = conn.CreateCommand())
                    {
                        cmd3.Transaction = tx;
                        cmd3.CommandText = "DELETE FROM pending_read_marks WHERE account_id = @acc;";
                        cmd3.Parameters.AddWithValue("@acc", accountId);
                        cmd3.ExecuteNonQuery();
                    }

                    tx.Commit();
                }

                using var vacCmd = conn.CreateCommand();
                vacCmd.CommandText = "PRAGMA incremental_vacuum(200);";
                vacCmd.ExecuteNonQuery();
            });
        }

        public void ClearAllEmails()
        {
            if (!File.Exists(_dbFilePath)) return;

            ExecuteWithRetry(() =>
            {
                using var conn = OpenConnection();
                using (var tx = conn.BeginTransaction())
                {
                    using var cmd = conn.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText = "DELETE FROM emails; DELETE FROM folder_sync_state;";
                    cmd.ExecuteNonQuery();
                    tx.Commit();
                }

                using (var vacCmd = conn.CreateCommand())
                {
                    vacCmd.CommandText = "VACUUM;";
                    vacCmd.ExecuteNonQuery();
                }

                using (var walCmd = conn.CreateCommand())
                {
                    walCmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
                    walCmd.ExecuteNonQuery();
                }
            });
        }

        public int PruneExpiredEmails(int retentionDays)
        {
            if (retentionDays <= 0 || !File.Exists(_dbFilePath)) return 0;

            return ExecuteWithRetry(() =>
            {
                long cutoffMs = DateTimeOffset.UtcNow.AddDays(-retentionDays).ToUnixTimeMilliseconds();
                int deleted;

                using var conn = OpenConnection();
                using (var tx = conn.BeginTransaction())
                {
                    using var cmd = conn.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText = "DELETE FROM emails WHERE date_utc < @cutoff;";
                    cmd.Parameters.AddWithValue("@cutoff", cutoffMs);
                    deleted = cmd.ExecuteNonQuery();
                    tx.Commit();
                }

                if (deleted > 0)
                {
                    using var vacCmd = conn.CreateCommand();
                    vacCmd.CommandText = "PRAGMA incremental_vacuum(200);";
                    vacCmd.ExecuteNonQuery();
                }

                return deleted;
            });
        }

        public MailDbPruneResult PruneByFolderRules(
            IReadOnlyDictionary<MailFolderType, MailFolderCacheRule> folderRules,
            bool removeDisabledFolders = true)
        {
            var result = new MailDbPruneResult();
            if (!File.Exists(_dbFilePath) || folderRules == null) return result;

            return ExecuteWithRetry(() =>
            {
                var res = new MailDbPruneResult();

                using var conn = OpenConnection();
                using (var tx = conn.BeginTransaction(deferred: false))
                {
                    foreach (MailFolderType folder in Enum.GetValues(typeof(MailFolderType)))
                    {
                        folderRules.TryGetValue(folder, out var rule);
                        int deleted = 0;

                        if (rule == null || !rule.Enabled)
                        {
                            if (removeDisabledFolders)
                            {
                                using (var delEmailsCmd = conn.CreateCommand())
                                {
                                    delEmailsCmd.Transaction = tx;
                                    delEmailsCmd.CommandText = "DELETE FROM emails WHERE folder = @folder;";
                                    delEmailsCmd.Parameters.AddWithValue("@folder", (int)folder);
                                    deleted = delEmailsCmd.ExecuteNonQuery();
                                }

                                using (var delStateCmd = conn.CreateCommand())
                                {
                                    delStateCmd.Transaction = tx;
                                    delStateCmd.CommandText = "DELETE FROM folder_sync_state WHERE folder = @folder;";
                                    delStateCmd.Parameters.AddWithValue("@folder", (int)folder);
                                    delStateCmd.ExecuteNonQuery();
                                }
                            }
                        }
                        else if (rule.RetentionDays > 0)
                        {
                            long cutoffMs = DateTimeOffset.UtcNow.AddDays(-rule.RetentionDays).ToUnixTimeMilliseconds();
                            using var pruneCmd = conn.CreateCommand();
                            pruneCmd.Transaction = tx;
                            pruneCmd.CommandText = "DELETE FROM emails WHERE folder = @folder AND date_utc < @cutoff;";
                            pruneCmd.Parameters.AddWithValue("@folder", (int)folder);
                            pruneCmd.Parameters.AddWithValue("@cutoff", cutoffMs);
                            deleted = pruneCmd.ExecuteNonQuery();
                        }

                        if (deleted > 0)
                        {
                            res.DeletedByFolder[folder] = deleted;
                            res.TotalDeleted += deleted;
                        }
                    }

                    tx.Commit();
                }

                if (res.TotalDeleted > 0)
                {
                    using var vacCmd = conn.CreateCommand();
                    vacCmd.CommandText = "PRAGMA incremental_vacuum(200);";
                    vacCmd.ExecuteNonQuery();
                }

                return res;
            });
        }

        public int DeleteFolderData(MailFolderType folder)
        {
            if (!File.Exists(_dbFilePath)) return 0;

            return ExecuteWithRetry(() =>
            {
                int deleted = 0;
                using var conn = OpenConnection();
                using (var tx = conn.BeginTransaction(deferred: false))
                {
                    using (var cmd1 = conn.CreateCommand())
                    {
                        cmd1.Transaction = tx;
                        cmd1.CommandText = "DELETE FROM emails WHERE folder = @folder;";
                        cmd1.Parameters.AddWithValue("@folder", (int)folder);
                        deleted = cmd1.ExecuteNonQuery();
                    }

                    using (var cmd2 = conn.CreateCommand())
                    {
                        cmd2.Transaction = tx;
                        cmd2.CommandText = "DELETE FROM folder_sync_state WHERE folder = @folder;";
                        cmd2.Parameters.AddWithValue("@folder", (int)folder);
                        cmd2.ExecuteNonQuery();
                    }

                    tx.Commit();
                }

                if (deleted > 0)
                {
                    using var vacCmd = conn.CreateCommand();
                    vacCmd.CommandText = "PRAGMA incremental_vacuum(200);";
                    vacCmd.ExecuteNonQuery();
                }

                return deleted;
            });
        }

        /// <summary>
        /// Crash-safe batched key rotation: appends a new 256-char key, re-encrypts all rows in batches
        /// of 50 under the new key, then retires prior keys once zero un-rotated rows remain.
        /// </summary>
        public (bool Rotated, int ReencryptedRows) RotateEncryptionKey(
            bool force = false,
            int rotationDays = 30,
            IProgress<string>? logger = null,
            CancellationToken ct = default)
        {
            if (!File.Exists(_dbFilePath) || !File.Exists(_keyVault.VaultFilePath))
            {
                return (false, 0);
            }

            using var rotationMutex = new Mutex(false, _rotationMutexName);
            bool acquiredRotationLock = false;
            try
            {
                try
                {
                    acquiredRotationLock = rotationMutex.WaitOne(0);
                }
                catch (AbandonedMutexException)
                {
                    acquiredRotationLock = true;
                }

                if (!acquiredRotationLock)
                {
                    // Another process is actively rotating keys right now
                    return (false, 0);
                }

                var meta = _keyVault.GetMetadataOnly();
                bool hasPendingKeys = meta.KeyCount > 1;
                bool intervalDue = rotationDays > 0 &&
                                   (!meta.LastRotatedUtc.HasValue || (DateTime.UtcNow - meta.LastRotatedUtc.Value).TotalDays >= rotationDays);

                if (!force && !hasPendingKeys && !intervalDue)
                {
                    return (false, 0);
                }

                // Only create a brand-new key if forced or interval elapsed (not when resuming an interrupted rotation).
                if (force || (!hasPendingKeys && intervalDue))
                {
                    _keyVault.BeginKeyRotation();
                }

                int totalReencrypted = 0;

                while (!ct.IsCancellationRequested)
                {
                    bool batchProcessedAny = ExecuteWithRetry(() =>
                    {
                        using var conn = OpenConnection();
                        using var tx = conn.BeginTransaction(deferred: false);
                        using var lease = _keyVault.AcquireKeyLease(createIfMissing: false);
                        if (!lease.HasKeys) return false;

                        int activeKeyId = lease.ActiveKeyId;
                        var batch = new List<(long RowId, string AccountId, MailFolderType Folder, uint Uid, byte[] EnvBlob, byte[]? BodyBlob)>();
                        using (var selCmd = conn.CreateCommand())
                        {
                            selCmd.Transaction = tx;
                            selCmd.CommandText = @"
SELECT id, account_id, folder, uid, envelope_enc, body_enc
FROM emails
WHERE key_id != @active_key_id
LIMIT @limit;";
                            selCmd.Parameters.AddWithValue("@active_key_id", activeKeyId);
                            selCmd.Parameters.AddWithValue("@limit", RotationBatchSize);

                            using var r = selCmd.ExecuteReader();
                            while (r.Read())
                            {
                                batch.Add((
                                    r.GetInt64(0),
                                    r.GetString(1),
                                    (MailFolderType)r.GetInt32(2),
                                    unchecked((uint)r.GetInt64(3)),
                                    (byte[])r[4],
                                    r.IsDBNull(5) ? null : (byte[])r[5]
                                ));
                            }
                        }

                        if (batch.Count > 0)
                        {
                            foreach (var row in batch)
                            {
                                if (ct.IsCancellationRequested) break;

                                string envAad = MailDbCrypto.BuildAad(row.AccountId, row.Folder, row.Uid, "env");
                                if (!MailDbCrypto.TryDecrypt(row.EnvBlob, lease, envAad, out byte[] envPlain, out _))
                                {
                                    DeleteRowsByIds(conn, tx, new[] { row.RowId });
                                    continue;
                                }

                                byte[] newEnvBlob;
                                try
                                {
                                    newEnvBlob = MailDbCrypto.Encrypt(envPlain, lease, envAad, compress: false);
                                }
                                finally
                                {
                                    CryptographicOperations.ZeroMemory(envPlain);
                                }

                                byte[]? newBodyBlob = null;
                                if (row.BodyBlob != null)
                                {
                                    string bodyAad = MailDbCrypto.BuildAad(row.AccountId, row.Folder, row.Uid, "body");
                                    if (!MailDbCrypto.TryDecrypt(row.BodyBlob, lease, bodyAad, out byte[] bodyPlain, out _))
                                    {
                                        newBodyBlob = null;
                                    }
                                    else
                                    {
                                        try
                                        {
                                            newBodyBlob = MailDbCrypto.Encrypt(bodyPlain, lease, bodyAad, compress: true);
                                        }
                                        finally
                                        {
                                            CryptographicOperations.ZeroMemory(bodyPlain);
                                        }
                                    }
                                }

                                using var updCmd = conn.CreateCommand();
                                updCmd.Transaction = tx;
                                updCmd.CommandText = @"
UPDATE emails
SET key_id = @active_key_id,
    envelope_enc = @env_enc,
    body_enc = @body_enc,
    has_full_body = @has_body
WHERE id = @id;";
                                updCmd.Parameters.AddWithValue("@active_key_id", activeKeyId);
                                updCmd.Parameters.AddWithValue("@env_enc", newEnvBlob);
                                updCmd.Parameters.AddWithValue("@body_enc", (object?)newBodyBlob ?? DBNull.Value);
                                updCmd.Parameters.AddWithValue("@has_body", newBodyBlob != null ? 1 : 0);
                                updCmd.Parameters.AddWithValue("@id", row.RowId);
                                updCmd.ExecuteNonQuery();
                                totalReencrypted++;
                            }

                            tx.Commit();
                            return true;
                        }

                        // Rotate drafts table rows as well
                        var draftBatch = new List<(string DraftId, string AccountId, byte[] PayloadBlob)>();
                        using (var selDraftsCmd = conn.CreateCommand())
                        {
                            selDraftsCmd.Transaction = tx;
                            selDraftsCmd.CommandText = @"
SELECT id, account_id, payload_enc
FROM drafts
WHERE key_id != @active_key_id
LIMIT @limit;";
                            selDraftsCmd.Parameters.AddWithValue("@active_key_id", activeKeyId);
                            selDraftsCmd.Parameters.AddWithValue("@limit", RotationBatchSize);

                            using var dr = selDraftsCmd.ExecuteReader();
                            while (dr.Read())
                            {
                                draftBatch.Add((dr.GetString(0), dr.GetString(1), (byte[])dr[2]));
                            }
                        }

                        if (draftBatch.Count > 0)
                        {
                            foreach (var dRow in draftBatch)
                            {
                                if (ct.IsCancellationRequested) break;
                                string draftAad = BuildDraftAad(dRow.DraftId, dRow.AccountId);
                                if (!MailDbCrypto.TryDecrypt(dRow.PayloadBlob, lease, draftAad, out byte[] draftPlain, out _))
                                {
                                    using var delDraftCmd = conn.CreateCommand();
                                    delDraftCmd.Transaction = tx;
                                    delDraftCmd.CommandText = "DELETE FROM drafts WHERE id = @id;";
                                    delDraftCmd.Parameters.AddWithValue("@id", dRow.DraftId);
                                    delDraftCmd.ExecuteNonQuery();
                                    continue;
                                }

                                byte[] newDraftBlob;
                                try
                                {
                                    newDraftBlob = MailDbCrypto.Encrypt(draftPlain, lease, draftAad, compress: true);
                                }
                                finally
                                {
                                    CryptographicOperations.ZeroMemory(draftPlain);
                                }

                                using var updDraftCmd = conn.CreateCommand();
                                updDraftCmd.Transaction = tx;
                                updDraftCmd.CommandText = "UPDATE drafts SET key_id = @active_key_id, payload_enc = @payload_enc WHERE id = @id;";
                                updDraftCmd.Parameters.AddWithValue("@active_key_id", activeKeyId);
                                updDraftCmd.Parameters.AddWithValue("@payload_enc", newDraftBlob);
                                updDraftCmd.Parameters.AddWithValue("@id", dRow.DraftId);
                                updDraftCmd.ExecuteNonQuery();
                                totalReencrypted++;
                            }

                            tx.Commit();
                            return true;
                        }

                        // Rotate send_requests table rows as well
                        var sendReqBatch = new List<(string ReqId, string AccountId, byte[] PayloadBlob)>();
                        using (var selSendCmd = conn.CreateCommand())
                        {
                            selSendCmd.Transaction = tx;
                            selSendCmd.CommandText = @"
SELECT id, account_id, payload_enc
FROM send_requests
WHERE key_id != @active_key_id
LIMIT @limit;";
                            selSendCmd.Parameters.AddWithValue("@active_key_id", activeKeyId);
                            selSendCmd.Parameters.AddWithValue("@limit", RotationBatchSize);

                            using var sr = selSendCmd.ExecuteReader();
                            while (sr.Read())
                            {
                                sendReqBatch.Add((sr.GetString(0), sr.GetString(1), (byte[])sr[2]));
                            }
                        }

                        if (sendReqBatch.Count == 0)
                        {
                            tx.Commit();
                            return false;
                        }

                        foreach (var sRow in sendReqBatch)
                        {
                            if (ct.IsCancellationRequested) break;
                            string reqAad = BuildSendRequestAad(sRow.ReqId, sRow.AccountId);
                            if (!MailDbCrypto.TryDecrypt(sRow.PayloadBlob, lease, reqAad, out byte[] reqPlain, out _))
                            {
                                using var delReqCmd = conn.CreateCommand();
                                delReqCmd.Transaction = tx;
                                delReqCmd.CommandText = "DELETE FROM send_requests WHERE id = @id;";
                                delReqCmd.Parameters.AddWithValue("@id", sRow.ReqId);
                                delReqCmd.ExecuteNonQuery();
                                continue;
                            }

                            byte[] newReqBlob;
                            try
                            {
                                newReqBlob = MailDbCrypto.Encrypt(reqPlain, lease, reqAad, compress: true);
                            }
                            finally
                            {
                                CryptographicOperations.ZeroMemory(reqPlain);
                            }

                            using var updReqCmd = conn.CreateCommand();
                            updReqCmd.Transaction = tx;
                            updReqCmd.CommandText = "UPDATE send_requests SET key_id = @active_key_id, payload_enc = @payload_enc WHERE id = @id;";
                            updReqCmd.Parameters.AddWithValue("@active_key_id", activeKeyId);
                            updReqCmd.Parameters.AddWithValue("@payload_enc", newReqBlob);
                            updReqCmd.Parameters.AddWithValue("@id", sRow.ReqId);
                            updReqCmd.ExecuteNonQuery();
                            totalReencrypted++;
                        }

                        tx.Commit();
                        return true;
                    });

                    if (!batchProcessedAny) break;
                    Thread.Yield();
                }

                if (!ct.IsCancellationRequested)
                {
                    bool retired = ExecuteWithRetry(() =>
                    {
                        using var conn = OpenConnection();
                        using var tx = conn.BeginTransaction(deferred: false);
                        var currentMeta = _keyVault.GetMetadataOnly();
                        if (!currentMeta.Exists || currentMeta.ActiveKeyId <= 0)
                        {
                            tx.Commit();
                            return false;
                        }

                        long remaining;
                        using (var countCmd = conn.CreateCommand())
                        {
                            countCmd.Transaction = tx;
                            countCmd.CommandText = @"
SELECT
    (SELECT COUNT(*) FROM emails WHERE key_id != @active_key_id) +
    (SELECT COUNT(*) FROM drafts WHERE key_id != @active_key_id) +
    (SELECT COUNT(*) FROM send_requests WHERE key_id != @active_key_id);";
                            countCmd.Parameters.AddWithValue("@active_key_id", currentMeta.ActiveKeyId);
                            remaining = Convert.ToInt64(countCmd.ExecuteScalar() ?? 0);
                        }

                        if (remaining == 0)
                        {
                            _keyVault.RetireKeysExcept(currentMeta.ActiveKeyId);
                            tx.Commit();
                            return true;
                        }

                        tx.Commit();
                        return false;
                    });

                    if (retired)
                    {
                        ExecuteWithRetry(() =>
                        {
                            using var conn = OpenConnection();
                            using var vacCmd = conn.CreateCommand();
                            vacCmd.CommandText = "PRAGMA incremental_vacuum(200);";
                            vacCmd.ExecuteNonQuery();
                        });
                    }
                }

                logger?.Report($"[✓] Mail database encryption key rotated ({totalReencrypted} record(s) re-encrypted).");
                return (true, totalReencrypted);
            }
            finally
            {
                if (acquiredRotationLock)
                {
                    try { rotationMutex.ReleaseMutex(); } catch { }
                }
            }
        }

        public void CompactDatabase()
        {
            if (!File.Exists(_dbFilePath)) return;

            ExecuteWithRetry(() =>
            {
                using var conn = OpenConnection();
                using (var vacCmd = conn.CreateCommand())
                {
                    vacCmd.CommandText = "VACUUM;";
                    vacCmd.ExecuteNonQuery();
                }
                using (var walCmd = conn.CreateCommand())
                {
                    walCmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
                    walCmd.ExecuteNonQuery();
                }
            });
        }

        public void CheckpointOnShutdown()
        {
            if (!_sqliteLoaded || !File.Exists(_dbFilePath)) return;
            try
            {
                using var conn = OpenConnection();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "PRAGMA busy_timeout = 500; PRAGMA wal_checkpoint(TRUNCATE);";
                cmd.ExecuteNonQuery();
            }
            catch { }
        }

        /// <summary>
        /// Collects database statistics without pulling decryption keys.
        /// </summary>
        public MailDbStats GetStats()
        {
            var vaultMeta = _keyVault.GetMetadataOnly();
            long sizeBytes = GetFileSize(_dbFilePath) + GetFileSize(_dbFilePath + "-wal") + GetFileSize(_dbFilePath + "-shm");

            if (!File.Exists(_dbFilePath))
            {
                return new MailDbStats
                {
                    Exists = false,
                    DatabaseSizeBytes = sizeBytes,
                    ActiveKeyId = vaultMeta.ActiveKeyId,
                    KeyCount = vaultMeta.KeyCount,
                    LastKeyRotationUtc = vaultMeta.LastRotatedUtc
                };
            }

            return ExecuteWithRetry(() =>
            {
                var folderCounts = new Dictionary<MailFolderType, int>();
                int totalEmails = 0;
                int fullBodies = 0;
                DateTimeOffset? oldest = null;
                DateTimeOffset? newest = null;

                using var conn = OpenConnection();
                using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText = @"
SELECT folder, COUNT(*), COALESCE(SUM(has_full_body), 0), MIN(date_utc), MAX(date_utc)
FROM emails
GROUP BY folder;";
                    using var r = cmd.ExecuteReader();
                    while (r.Read())
                    {
                        var folder = (MailFolderType)r.GetInt32(0);
                        int count = r.GetInt32(1);
                        int bodies = r.GetInt32(2);
                        totalEmails += count;
                        fullBodies += bodies;
                        folderCounts[folder] = count;

                        if (!r.IsDBNull(3))
                        {
                            var minDt = DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(3));
                            if (!oldest.HasValue || minDt < oldest.Value) oldest = minDt;
                        }
                        if (!r.IsDBNull(4))
                        {
                            var maxDt = DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(4));
                            if (!newest.HasValue || maxDt > newest.Value) newest = maxDt;
                        }
                    }
                }

                return new MailDbStats
                {
                    Exists = true,
                    TotalEmails = totalEmails,
                    EmailsWithFullBody = fullBodies,
                    FolderCounts = folderCounts,
                    DatabaseSizeBytes = GetFileSize(_dbFilePath) + GetFileSize(_dbFilePath + "-wal") + GetFileSize(_dbFilePath + "-shm"),
                    ActiveKeyId = vaultMeta.ActiveKeyId,
                    KeyCount = vaultMeta.KeyCount,
                    LastKeyRotationUtc = vaultMeta.LastRotatedUtc,
                    OldestEmailUtc = oldest,
                    NewestEmailUtc = newest
                };
            });
        }

        private static long GetFileSize(string path)
        {
            try
            {
                return File.Exists(path) ? new FileInfo(path).Length : 0;
            }
            catch
            {
                return 0;
            }
        }

        private static byte[] EncryptEnvelope(EmailItem email, MailDbKeyLease lease)
        {
            var payload = new EncryptedEnvelopePayload
            {
                Subject = email.Subject ?? string.Empty,
                Sender = email.Sender ?? string.Empty,
                AccountName = email.AccountName ?? string.Empty,
                AccountEmail = email.AccountEmail ?? string.Empty,
                DateOffsetMinutes = (short)Math.Clamp((int)email.Date.Offset.TotalMinutes, short.MinValue, short.MaxValue),
                MessageId = email.MessageId,
                InReplyTo = email.InReplyTo,
                References = email.References != null && email.References.Count > 0 ? email.References : null,
                Summary = email.Summary ?? string.Empty,
                ErrorMessage = email.ErrorMessage,
                Attachments = email.Attachments != null && email.Attachments.Count > 0 ? email.Attachments : null
            };

            byte[] utf8 = JsonSerializer.SerializeToUtf8Bytes(payload, PayloadJsonOptions);
            try
            {
                string aad = MailDbCrypto.BuildAad(email.AccountId, email.Folder, email.UniqueId, "env");
                return MailDbCrypto.Encrypt(utf8, lease, aad, compress: false);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(utf8);
            }
        }

        private static byte[] EncryptBody(EmailItem email, MailDbKeyLease lease)
        {
            var payload = new EncryptedBodyPayload
            {
                RawBody = email.RawBody ?? string.Empty,
                HtmlBody = email.HtmlBody,
                CleanBody = email.CleanBody ?? string.Empty,
                DisplayBody = email.DisplayBody ?? string.Empty,
                DisplayRtf = email.DisplayRtf,
                ExtractedLinks = email.ExtractedLinks != null && email.ExtractedLinks.Count > 0 ? email.ExtractedLinks : null
            };

            byte[] utf8 = JsonSerializer.SerializeToUtf8Bytes(payload, PayloadJsonOptions);
            try
            {
                string aad = MailDbCrypto.BuildAad(email.AccountId, email.Folder, email.UniqueId, "body");
                return MailDbCrypto.Encrypt(utf8, lease, aad, compress: true);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(utf8);
            }
        }

        private static void PreserveExistingSummaryIfNeeded(
            SqliteConnection conn,
            SqliteTransaction tx,
            MailDbKeyLease lease,
            EmailItem incoming)
        {
            bool incomingHasCompletedSummary = incoming.Status == SummaryState.Completed && !string.IsNullOrWhiteSpace(incoming.Summary);
            if (incomingHasCompletedSummary) return;

            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = @"
SELECT priority, summary_state, envelope_enc
FROM emails
WHERE account_id = @acc AND folder = @folder AND uid = @uid
LIMIT 1;";
            cmd.Parameters.AddWithValue("@acc", incoming.AccountId);
            cmd.Parameters.AddWithValue("@folder", (int)incoming.Folder);
            cmd.Parameters.AddWithValue("@uid", (long)incoming.UniqueId);

            using var reader = cmd.ExecuteReader();
            if (!reader.Read()) return;

            int existingState = reader.GetInt32(1);
            if (existingState != (int)SummaryState.Completed) return;

            int? existingPriority = reader.IsDBNull(0) ? null : reader.GetInt32(0);
            byte[] existingEnvBlob = (byte[])reader[2];
            reader.Close();

            string aad = MailDbCrypto.BuildAad(incoming.AccountId, incoming.Folder, incoming.UniqueId, "env");
            if (!MailDbCrypto.TryDecrypt(existingEnvBlob, lease, aad, out byte[] existingJson, out _))
            {
                return;
            }

            try
            {
                var existingEnv = JsonSerializer.Deserialize<EncryptedEnvelopePayload>(existingJson, PayloadJsonOptions);
                if (existingEnv != null && !string.IsNullOrWhiteSpace(existingEnv.Summary))
                {
                    incoming.Summary = existingEnv.Summary;
                    incoming.ErrorMessage = existingEnv.ErrorMessage;
                    incoming.Priority = existingPriority;
                    incoming.Status = SummaryState.Completed;
                }
            }
            catch { }
            finally
            {
                CryptographicOperations.ZeroMemory(existingJson);
            }
        }

        private static void PreserveExistingHtmlBodyIfNeeded(
            SqliteConnection conn,
            SqliteTransaction tx,
            MailDbKeyLease lease,
            EmailItem incoming)
        {
            if (!incoming.IsBodyLoaded || !string.IsNullOrWhiteSpace(incoming.HtmlBody)) return;

            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = @"
SELECT body_enc
FROM emails
WHERE account_id = @acc AND folder = @folder AND uid = @uid AND has_full_body = 1 AND body_enc IS NOT NULL
LIMIT 1;";
            cmd.Parameters.AddWithValue("@acc", incoming.AccountId);
            cmd.Parameters.AddWithValue("@folder", (int)incoming.Folder);
            cmd.Parameters.AddWithValue("@uid", (long)incoming.UniqueId);

            object? res = cmd.ExecuteScalar();
            if (res is not byte[] existingBodyBlob) return;

            string aad = MailDbCrypto.BuildAad(incoming.AccountId, incoming.Folder, incoming.UniqueId, "body");
            if (!MailDbCrypto.TryDecrypt(existingBodyBlob, lease, aad, out byte[] existingJson, out _))
            {
                return;
            }

            try
            {
                var existingBody = JsonSerializer.Deserialize<EncryptedBodyPayload>(existingJson, PayloadJsonOptions);
                if (existingBody != null && !string.IsNullOrWhiteSpace(existingBody.HtmlBody))
                {
                    incoming.HtmlBody = existingBody.HtmlBody;
                }
            }
            catch { }
            finally
            {
                CryptographicOperations.ZeroMemory(existingJson);
            }
        }

        private static int? GetExistingBodyKeyId(
            SqliteConnection conn,
            SqliteTransaction tx,
            string accountId,
            MailFolderType folder,
            uint uid)
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT body_enc FROM emails WHERE account_id = @acc AND folder = @folder AND uid = @uid LIMIT 1;";
            cmd.Parameters.AddWithValue("@acc", accountId);
            cmd.Parameters.AddWithValue("@folder", (int)folder);
            cmd.Parameters.AddWithValue("@uid", (long)uid);

            object? res = cmd.ExecuteScalar();
            if (res is byte[] blob && blob.Length >= MailDbCrypto.HeaderSize)
            {
                return BinaryPrimitives.ReadInt32LittleEndian(blob.AsSpan(1, 4));
            }
            return null;
        }

        private static int? GetExistingEnvelopeKeyId(
            SqliteConnection conn,
            SqliteTransaction tx,
            string accountId,
            MailFolderType folder,
            uint uid)
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT envelope_enc FROM emails WHERE account_id = @acc AND folder = @folder AND uid = @uid LIMIT 1;";
            cmd.Parameters.AddWithValue("@acc", accountId);
            cmd.Parameters.AddWithValue("@folder", (int)folder);
            cmd.Parameters.AddWithValue("@uid", (long)uid);

            object? res = cmd.ExecuteScalar();
            if (res is byte[] blob && blob.Length >= MailDbCrypto.HeaderSize)
            {
                return BinaryPrimitives.ReadInt32LittleEndian(blob.AsSpan(1, 4));
            }
            return null;
        }

        private static int DeleteUidsInternal(
            SqliteConnection conn,
            SqliteTransaction tx,
            string accountId,
            MailFolderType folder,
            List<uint> uids)
        {
            int total = 0;
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "DELETE FROM emails WHERE account_id = @acc AND folder = @folder AND uid = @uid;";
            cmd.Parameters.AddWithValue("@acc", accountId);
            cmd.Parameters.AddWithValue("@folder", (int)folder);
            var pUid = cmd.Parameters.Add("@uid", SqliteType.Integer);

            foreach (uint uid in uids)
            {
                pUid.Value = (long)uid;
                total += cmd.ExecuteNonQuery();
            }
            return total;
        }

        private static void DeleteRowsByIds(SqliteConnection conn, List<long> rowIds)
        {
            using var tx = conn.BeginTransaction();
            DeleteRowsByIds(conn, tx, rowIds);
            tx.Commit();
        }

        private static void DeleteRowsByIds(SqliteConnection conn, SqliteTransaction tx, IEnumerable<long> rowIds)
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "DELETE FROM emails WHERE id = @id;";
            var pId = cmd.Parameters.Add("@id", SqliteType.Integer);
            foreach (long id in rowIds)
            {
                pId.Value = id;
                cmd.ExecuteNonQuery();
            }
        }

        // ==========================================
        // Cached Email Lookup, Search & Triage Helpers
        // ==========================================

        public EmailItem? GetEmailByUid(
            string accountId,
            MailFolderType folder,
            uint uid,
            EmailAccount? account,
            bool loadBody = true)
        {
            if (string.IsNullOrWhiteSpace(accountId) || uid == 0 || !File.Exists(_dbFilePath))
            {
                return null;
            }

            return ExecuteWithRetry(() =>
            {
                using var lease = _keyVault.AcquireKeyLease(createIfMissing: false);
                if (!lease.HasKeys) return null;

                using var conn = OpenConnection();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = @"
SELECT id, uid_validity, date_utc, is_read, is_archived, is_mailing_list, has_newsletter_footer,
       priority, summary_state, has_full_body, envelope_enc, body_enc
FROM emails
WHERE account_id = @acc AND folder = @folder AND uid = @uid
LIMIT 1;";
                cmd.Parameters.AddWithValue("@acc", accountId);
                cmd.Parameters.AddWithValue("@folder", (int)folder);
                cmd.Parameters.AddWithValue("@uid", (long)uid);

                using var reader = cmd.ExecuteReader();
                if (!reader.Read()) return null;

                long rowId = reader.GetInt64(0);
                uint uidValidity = unchecked((uint)reader.GetInt64(1));
                long dateUtcMs = reader.GetInt64(2);
                bool isRead = reader.GetInt64(3) != 0;
                bool isArchived = reader.GetInt64(4) != 0;
                bool isMailingList = reader.GetInt64(5) != 0;
                bool hasNewsletterFooter = reader.GetInt64(6) != 0;
                int? priority = reader.IsDBNull(7) ? null : reader.GetInt32(7);
                var summaryState = (SummaryState)reader.GetInt32(8);
                byte[] envBlob = (byte[])reader[10];
                byte[]? bodyBlob = reader.IsDBNull(11) ? null : (byte[])reader[11];

                string envAad = MailDbCrypto.BuildAad(accountId, folder, uid, "env");
                if (!MailDbCrypto.TryDecrypt(envBlob, lease, envAad, out byte[] envJsonBytes, out _))
                {
                    return null;
                }

                EncryptedEnvelopePayload? envPayload;
                try
                {
                    envPayload = JsonSerializer.Deserialize<EncryptedEnvelopePayload>(envJsonBytes, PayloadJsonOptions);
                }
                catch
                {
                    return null;
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(envJsonBytes);
                }

                if (envPayload == null) return null;

                var offset = TimeSpan.FromMinutes(envPayload.DateOffsetMinutes);
                var item = new EmailItem
                {
                    Id = $"{accountId}:{(int)folder}:{uid}",
                    DbRowId = rowId,
                    AccountId = accountId,
                    UniqueId = uid,
                    UidValidity = uidValidity,
                    AccountName = account?.Name ?? envPayload.AccountName,
                    AccountEmail = account?.Email ?? envPayload.AccountEmail,
                    Subject = envPayload.Subject,
                    Sender = envPayload.Sender,
                    Date = DateTimeOffset.FromUnixTimeMilliseconds(dateUtcMs).ToOffset(offset),
                    MessageId = envPayload.MessageId,
                    InReplyTo = envPayload.InReplyTo,
                    References = envPayload.References ?? new List<string>(),
                    Summary = envPayload.Summary ?? string.Empty,
                    ErrorMessage = envPayload.ErrorMessage,
                    Attachments = envPayload.Attachments ?? new List<EmailAttachmentInfo>(),
                    IsRead = isRead,
                    IsArchived = isArchived,
                    Folder = folder,
                    Priority = priority,
                    Status = summaryState == SummaryState.Summarizing ? SummaryState.Pending : summaryState,
                    IsMailingList = isMailingList,
                    HasNewsletterFooter = hasNewsletterFooter,
                    IsBodyLoaded = false
                };

                if (loadBody && bodyBlob != null)
                {
                    string bodyAad = MailDbCrypto.BuildAad(accountId, folder, uid, "body");
                    if (MailDbCrypto.TryDecrypt(bodyBlob, lease, bodyAad, out byte[] bodyJsonBytes, out _))
                    {
                        try
                        {
                            var bodyPayload = JsonSerializer.Deserialize<EncryptedBodyPayload>(bodyJsonBytes, PayloadJsonOptions);
                            if (bodyPayload != null)
                            {
                                item.RawBody = bodyPayload.RawBody ?? string.Empty;
                                item.HtmlBody = bodyPayload.HtmlBody;
                                item.CleanBody = bodyPayload.CleanBody ?? string.Empty;
                                item.DisplayBody = bodyPayload.DisplayBody ?? string.Empty;
                                item.DisplayRtf = bodyPayload.DisplayRtf;
                                item.ExtractedLinks = bodyPayload.ExtractedLinks ?? new List<EmailLink>();
                                item.IsBodyLoaded = true;
                            }
                        }
                        catch { }
                        finally
                        {
                            CryptographicOperations.ZeroMemory(bodyJsonBytes);
                        }
                    }
                }

                return item;
            });
        }

        public List<EmailItem> SearchCachedEmails(
            IReadOnlyList<EmailAccount> accounts,
            string? query = null,
            string? sender = null,
            string? subject = null,
            MailFolderType? folder = null,
            DateTimeOffset? sinceUtc = null,
            DateTimeOffset? beforeUtc = null,
            bool unreadOnly = false,
            int limit = 25,
            bool searchBodies = true)
        {
            var results = new List<EmailItem>();
            if (accounts == null || accounts.Count == 0 || !File.Exists(_dbFilePath))
            {
                return results;
            }

            limit = Math.Clamp(limit, 1, 200);
            var accountLookup = accounts
                .Where(a => !string.IsNullOrWhiteSpace(a.Id))
                .ToDictionary(a => a.Id, StringComparer.OrdinalIgnoreCase);

            if (accountLookup.Count == 0) return results;

            return ExecuteWithRetry(() =>
            {
                results.Clear();
                using var lease = _keyVault.AcquireKeyLease(createIfMissing: false);
                if (!lease.HasKeys) return results;

                using var conn = OpenConnection();
                using var cmd = conn.CreateCommand();

                var paramNames = new List<string>();
                int idx = 0;
                foreach (var accId in accountLookup.Keys)
                {
                    string p = $"@acc{idx++}";
                    paramNames.Add(p);
                    cmd.Parameters.AddWithValue(p, accId);
                }

                string sql = $@"
SELECT id, account_id, folder, uid, uid_validity, date_utc, is_read, is_archived,
       is_mailing_list, has_newsletter_footer, priority, summary_state,
       has_full_body, envelope_enc, body_enc
FROM emails
WHERE account_id IN ({string.Join(",", paramNames)})";

                if (folder.HasValue)
                {
                    sql += " AND folder = @folder";
                    cmd.Parameters.AddWithValue("@folder", (int)folder.Value);
                }

                if (unreadOnly)
                {
                    sql += " AND is_read = 0";
                }

                if (sinceUtc.HasValue)
                {
                    sql += " AND date_utc >= @since";
                    cmd.Parameters.AddWithValue("@since", sinceUtc.Value.ToUnixTimeMilliseconds());
                }

                if (beforeUtc.HasValue)
                {
                    sql += " AND date_utc <= @before";
                    cmd.Parameters.AddWithValue("@before", beforeUtc.Value.ToUnixTimeMilliseconds());
                }

                sql += " ORDER BY date_utc DESC;";
                cmd.CommandText = sql;

                bool hasQuery = !string.IsNullOrWhiteSpace(query);
                bool hasSender = !string.IsNullOrWhiteSpace(sender);
                bool hasSubject = !string.IsNullOrWhiteSpace(subject);

                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    long rowId = reader.GetInt64(0);
                    string accountId = reader.GetString(1);
                    var rowFolder = (MailFolderType)reader.GetInt32(2);
                    uint uid = unchecked((uint)reader.GetInt64(3));
                    uint uidValidity = unchecked((uint)reader.GetInt64(4));
                    long dateUtcMs = reader.GetInt64(5);
                    bool isRead = reader.GetInt64(6) != 0;
                    bool isArchived = reader.GetInt64(7) != 0;
                    bool isMailingList = reader.GetInt64(8) != 0;
                    bool hasNewsletterFooter = reader.GetInt64(9) != 0;
                    int? priority = reader.IsDBNull(10) ? null : reader.GetInt32(10);
                    var summaryState = (SummaryState)reader.GetInt32(11);
                    byte[] envBlob = (byte[])reader[13];
                    byte[]? bodyBlob = reader.IsDBNull(14) ? null : (byte[])reader[14];

                    string envAad = MailDbCrypto.BuildAad(accountId, rowFolder, uid, "env");
                    if (!MailDbCrypto.TryDecrypt(envBlob, lease, envAad, out byte[] envJsonBytes, out _))
                    {
                        continue;
                    }

                    EncryptedEnvelopePayload? envPayload;
                    try
                    {
                        envPayload = JsonSerializer.Deserialize<EncryptedEnvelopePayload>(envJsonBytes, PayloadJsonOptions);
                    }
                    catch
                    {
                        continue;
                    }
                    finally
                    {
                        CryptographicOperations.ZeroMemory(envJsonBytes);
                    }

                    if (envPayload == null) continue;

                    if (hasSender && (envPayload.Sender == null || !envPayload.Sender.Contains(sender!, StringComparison.OrdinalIgnoreCase)))
                    {
                        continue;
                    }

                    if (hasSubject && (envPayload.Subject == null || !envPayload.Subject.Contains(subject!, StringComparison.OrdinalIgnoreCase)))
                    {
                        continue;
                    }

                    bool matchedQuery = !hasQuery ||
                        (!string.IsNullOrEmpty(envPayload.Subject) && envPayload.Subject.Contains(query!, StringComparison.OrdinalIgnoreCase)) ||
                        (!string.IsNullOrEmpty(envPayload.Sender) && envPayload.Sender.Contains(query!, StringComparison.OrdinalIgnoreCase)) ||
                        (!string.IsNullOrEmpty(envPayload.Summary) && envPayload.Summary.Contains(query!, StringComparison.OrdinalIgnoreCase));

                    if (!matchedQuery && hasQuery && searchBodies && bodyBlob != null)
                    {
                        string bodyAad = MailDbCrypto.BuildAad(accountId, rowFolder, uid, "body");
                        if (MailDbCrypto.TryDecrypt(bodyBlob, lease, bodyAad, out byte[] bodyJsonBytes, out _))
                        {
                            try
                            {
                                var bodyPayload = JsonSerializer.Deserialize<EncryptedBodyPayload>(bodyJsonBytes, PayloadJsonOptions);
                                if (bodyPayload != null)
                                {
                                    matchedQuery =
                                        (!string.IsNullOrEmpty(bodyPayload.CleanBody) && bodyPayload.CleanBody.Contains(query!, StringComparison.OrdinalIgnoreCase)) ||
                                        (!string.IsNullOrEmpty(bodyPayload.RawBody) && bodyPayload.RawBody.Contains(query!, StringComparison.OrdinalIgnoreCase));
                                }
                            }
                            catch { }
                            finally
                            {
                                CryptographicOperations.ZeroMemory(bodyJsonBytes);
                            }
                        }
                    }

                    if (!matchedQuery) continue;

                    accountLookup.TryGetValue(accountId, out var acc);
                    var offset = TimeSpan.FromMinutes(envPayload.DateOffsetMinutes);

                    results.Add(new EmailItem
                    {
                        Id = $"{accountId}:{(int)rowFolder}:{uid}",
                        DbRowId = rowId,
                        AccountId = accountId,
                        UniqueId = uid,
                        UidValidity = uidValidity,
                        AccountName = acc?.Name ?? envPayload.AccountName,
                        AccountEmail = acc?.Email ?? envPayload.AccountEmail,
                        Subject = envPayload.Subject ?? string.Empty,
                        Sender = envPayload.Sender ?? string.Empty,
                        Date = DateTimeOffset.FromUnixTimeMilliseconds(dateUtcMs).ToOffset(offset),
                        MessageId = envPayload.MessageId,
                        InReplyTo = envPayload.InReplyTo,
                        References = envPayload.References ?? new List<string>(),
                        Summary = envPayload.Summary ?? string.Empty,
                        ErrorMessage = envPayload.ErrorMessage,
                        Attachments = envPayload.Attachments ?? new List<EmailAttachmentInfo>(),
                        IsRead = isRead,
                        IsArchived = isArchived,
                        Folder = rowFolder,
                        Priority = priority,
                        Status = summaryState == SummaryState.Summarizing ? SummaryState.Pending : summaryState,
                        IsMailingList = isMailingList,
                        HasNewsletterFooter = hasNewsletterFooter,
                        IsBodyLoaded = false
                    });

                    if (results.Count >= limit) break;
                }

                return results;
            });
        }

        public void UpdateEmailReadStatus(string accountId, MailFolderType folder, IEnumerable<uint> uids, bool isRead)
        {
            if (string.IsNullOrWhiteSpace(accountId) || uids == null || !File.Exists(_dbFilePath)) return;
            var uidList = uids.Where(u => u > 0).Distinct().ToList();
            if (uidList.Count == 0) return;

            ExecuteWithRetry(() =>
            {
                using var conn = OpenConnection();
                using var tx = conn.BeginTransaction();
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = @"
UPDATE emails
SET is_read = @is_read
WHERE account_id = @acc AND folder = @folder AND uid = @uid;";
                cmd.Parameters.AddWithValue("@is_read", isRead ? 1 : 0);
                cmd.Parameters.AddWithValue("@acc", accountId);
                cmd.Parameters.AddWithValue("@folder", (int)folder);
                var pUid = cmd.Parameters.Add("@uid", SqliteType.Integer);

                foreach (uint uid in uidList)
                {
                    pUid.Value = (long)uid;
                    cmd.ExecuteNonQuery();
                }

                RecalculateFolderUnreadCountInternal(conn, tx, accountId, folder);

                tx.Commit();
            });
        }

        private static void RecalculateFolderUnreadCountInternal(
            SqliteConnection conn,
            SqliteTransaction tx,
            string accountId,
            MailFolderType folder)
        {
            int unreadCount;
            using (var countCmd = conn.CreateCommand())
            {
                countCmd.Transaction = tx;
                countCmd.CommandText = @"
SELECT COUNT(*)
FROM emails
WHERE account_id = @acc AND folder = @folder AND is_read = 0;";
                countCmd.Parameters.AddWithValue("@acc", accountId);
                countCmd.Parameters.AddWithValue("@folder", (int)folder);
                unreadCount = Convert.ToInt32(countCmd.ExecuteScalar() ?? 0);
            }

            using (var updStateCmd = conn.CreateCommand())
            {
                updStateCmd.Transaction = tx;
                updStateCmd.CommandText = @"
UPDATE folder_sync_state
SET unread_count = @cnt
WHERE account_id = @acc AND folder = @folder;";
                updStateCmd.Parameters.AddWithValue("@cnt", unreadCount);
                updStateCmd.Parameters.AddWithValue("@acc", accountId);
                updStateCmd.Parameters.AddWithValue("@folder", (int)folder);
                updStateCmd.ExecuteNonQuery();
            }
        }

        public int GetTotalUnreadInboxCount(IEnumerable<string> enabledAccountIds)
        {
            if (enabledAccountIds == null || !File.Exists(_dbFilePath)) return 0;
            var ids = enabledAccountIds
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (ids.Count == 0) return 0;

            return ExecuteWithRetry(() =>
            {
                using var conn = OpenConnection();
                using var cmd = conn.CreateCommand();
                var paramNames = new List<string>(ids.Count);
                for (int i = 0; i < ids.Count; i++)
                {
                    string p = $"@a{i}";
                    paramNames.Add(p);
                    cmd.Parameters.AddWithValue(p, ids[i]);
                }
                cmd.Parameters.AddWithValue("@folder", (int)MailFolderType.Inbox);
                cmd.CommandText = $@"
SELECT COUNT(*)
FROM emails
WHERE folder = @folder AND is_read = 0 AND account_id IN ({string.Join(", ", paramNames)});";
                return Convert.ToInt32(cmd.ExecuteScalar() ?? 0);
            });
        }

        public void EnqueuePendingReadMarks(string accountId, MailFolderType folder, IEnumerable<uint> uids, bool isRead)
        {
            if (string.IsNullOrWhiteSpace(accountId) || uids == null) return;
            var uidList = uids.Where(u => u > 0).Distinct().ToList();
            if (uidList.Count == 0) return;

            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            ExecuteWithRetry(() =>
            {
                using var conn = OpenConnection();
                using var tx = conn.BeginTransaction();
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = @"
INSERT INTO pending_read_marks(account_id, folder, uid, target_is_read, queued_utc, attempts)
VALUES(@acc, @folder, @uid, @is_read, @queued_utc, 0)
ON CONFLICT(account_id, folder, uid) DO UPDATE SET
    target_is_read = excluded.target_is_read,
    queued_utc     = excluded.queued_utc,
    attempts       = 0;";
                cmd.Parameters.AddWithValue("@acc", accountId);
                cmd.Parameters.AddWithValue("@folder", (int)folder);
                cmd.Parameters.AddWithValue("@is_read", isRead ? 1 : 0);
                cmd.Parameters.AddWithValue("@queued_utc", nowMs);
                var pUid = cmd.Parameters.Add("@uid", SqliteType.Integer);

                foreach (uint uid in uidList)
                {
                    pUid.Value = (long)uid;
                    cmd.ExecuteNonQuery();
                }

                tx.Commit();
            });
        }

        public bool HasPendingReadMarks()
        {
            if (!File.Exists(_dbFilePath)) return false;

            return ExecuteWithRetry(() =>
            {
                using var conn = OpenConnection();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT 1 FROM pending_read_marks LIMIT 1;";
                object? res = cmd.ExecuteScalar();
                return res != null && res != DBNull.Value;
            });
        }

        public List<PendingReadMark> GetPendingReadMarks()
        {
            var results = new List<PendingReadMark>();
            if (!File.Exists(_dbFilePath)) return results;

            return ExecuteWithRetry(() =>
            {
                results.Clear();
                using var conn = OpenConnection();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = @"
SELECT account_id, folder, uid, target_is_read, queued_utc, attempts
FROM pending_read_marks
ORDER BY queued_utc ASC;";
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    results.Add(new PendingReadMark(
                        AccountId: reader.GetString(0),
                        Folder: (MailFolderType)reader.GetInt32(1),
                        Uid: unchecked((uint)reader.GetInt64(2)),
                        TargetIsRead: reader.GetInt32(3) != 0,
                        QueuedUtcMs: reader.GetInt64(4),
                        Attempts: reader.GetInt32(5)));
                }
                return results;
            });
        }

        public void RemovePendingReadMarks(string accountId, MailFolderType folder, IEnumerable<uint> uids)
        {
            if (string.IsNullOrWhiteSpace(accountId) || uids == null || !File.Exists(_dbFilePath)) return;
            var uidList = uids.Where(u => u > 0).Distinct().ToList();
            if (uidList.Count == 0) return;

            ExecuteWithRetry(() =>
            {
                using var conn = OpenConnection();
                using var tx = conn.BeginTransaction();
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = @"
DELETE FROM pending_read_marks
WHERE account_id = @acc AND folder = @folder AND uid = @uid;";
                cmd.Parameters.AddWithValue("@acc", accountId);
                cmd.Parameters.AddWithValue("@folder", (int)folder);
                var pUid = cmd.Parameters.Add("@uid", SqliteType.Integer);

                foreach (uint uid in uidList)
                {
                    pUid.Value = (long)uid;
                    cmd.ExecuteNonQuery();
                }

                tx.Commit();
            });
        }

        public void IncrementPendingReadMarkAttempts(string accountId, MailFolderType folder, IEnumerable<uint> uids, int maxAttempts = 5)
        {
            if (string.IsNullOrWhiteSpace(accountId) || uids == null || !File.Exists(_dbFilePath)) return;
            var uidList = uids.Where(u => u > 0).Distinct().ToList();
            if (uidList.Count == 0) return;

            int effectiveMax = Math.Max(1, maxAttempts);
            ExecuteWithRetry(() =>
            {
                using var conn = OpenConnection();
                using var tx = conn.BeginTransaction();

                using (var updCmd = conn.CreateCommand())
                {
                    updCmd.Transaction = tx;
                    updCmd.CommandText = @"
UPDATE pending_read_marks
SET attempts = attempts + 1
WHERE account_id = @acc AND folder = @folder AND uid = @uid;";
                    updCmd.Parameters.AddWithValue("@acc", accountId);
                    updCmd.Parameters.AddWithValue("@folder", (int)folder);
                    var pUid = updCmd.Parameters.Add("@uid", SqliteType.Integer);

                    foreach (uint uid in uidList)
                    {
                        pUid.Value = (long)uid;
                        updCmd.ExecuteNonQuery();
                    }
                }

                using (var pruneCmd = conn.CreateCommand())
                {
                    pruneCmd.Transaction = tx;
                    pruneCmd.CommandText = @"
DELETE FROM pending_read_marks
WHERE account_id = @acc AND folder = @folder AND attempts >= @max;";
                    pruneCmd.Parameters.AddWithValue("@acc", accountId);
                    pruneCmd.Parameters.AddWithValue("@folder", (int)folder);
                    pruneCmd.Parameters.AddWithValue("@max", effectiveMax);
                    pruneCmd.ExecuteNonQuery();
                }

                tx.Commit();
            });
        }

        // ==========================================
        // Encrypted Drafts CRUD
        // ==========================================

        private static string BuildDraftAad(string draftId, string accountId) => $"draft|{draftId}|{accountId}";

        public List<MailDraft> ListDrafts(string? accountId = null, DraftOrigin? originFilter = null)
        {
            var drafts = new List<MailDraft>();
            if (!File.Exists(_dbFilePath)) return drafts;

            return ExecuteWithRetry(() =>
            {
                drafts.Clear();
                using var lease = _keyVault.AcquireKeyLease(createIfMissing: false);
                if (!lease.HasKeys) return drafts;

                using var conn = OpenConnection();
                using var cmd = conn.CreateCommand();

                string sql = @"
SELECT id, account_id, origin, is_synced_server, server_uid, server_uid_validity,
       created_utc, updated_utc, payload_enc
FROM drafts
WHERE 1 = 1";

                if (!string.IsNullOrWhiteSpace(accountId))
                {
                    sql += " AND account_id = @acc";
                    cmd.Parameters.AddWithValue("@acc", accountId);
                }

                if (originFilter.HasValue)
                {
                    sql += " AND origin = @origin";
                    cmd.Parameters.AddWithValue("@origin", (int)originFilter.Value);
                }

                sql += " ORDER BY updated_utc DESC;";
                cmd.CommandText = sql;

                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    var draft = ReadDraftFromReader(reader, lease);
                    if (draft != null)
                    {
                        drafts.Add(draft);
                    }
                }

                return drafts;
            });
        }

        public MailDraft? GetDraft(string draftId)
        {
            if (string.IsNullOrWhiteSpace(draftId) || !File.Exists(_dbFilePath)) return null;

            return ExecuteWithRetry(() =>
            {
                using var lease = _keyVault.AcquireKeyLease(createIfMissing: false);
                if (!lease.HasKeys) return null;

                using var conn = OpenConnection();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = @"
SELECT id, account_id, origin, is_synced_server, server_uid, server_uid_validity,
       created_utc, updated_utc, payload_enc
FROM drafts
WHERE id = @id
LIMIT 1;";
                cmd.Parameters.AddWithValue("@id", draftId.Trim());

                using var reader = cmd.ExecuteReader();
                if (!reader.Read()) return null;

                return ReadDraftFromReader(reader, lease);
            });
        }

        public void UpsertDraft(MailDraft draft)
        {
            if (draft == null) throw new ArgumentNullException(nameof(draft));
            if (string.IsNullOrWhiteSpace(draft.Id)) draft.Id = Guid.NewGuid().ToString("N");
            if (draft.CreatedUtc == default) draft.CreatedUtc = DateTimeOffset.UtcNow;
            draft.UpdatedUtc = DateTimeOffset.UtcNow;

            ExecuteWithRetry(() =>
            {
                using var lease = _keyVault.AcquireKeyLease(createIfMissing: true);
                using var conn = OpenConnection();
                using var tx = conn.BeginTransaction();

                var payload = new EncryptedDraftPayload
                {
                    AccountName = draft.AccountName ?? string.Empty,
                    AccountEmail = draft.AccountEmail ?? string.Empty,
                    CreatedBy = string.IsNullOrWhiteSpace(draft.CreatedBy) ? "ui" : draft.CreatedBy,
                    To = draft.To ?? string.Empty,
                    Cc = draft.Cc ?? string.Empty,
                    Bcc = draft.Bcc ?? string.Empty,
                    Subject = draft.Subject ?? string.Empty,
                    BodyMarkdown = draft.BodyMarkdown ?? string.Empty,
                    InReplyTo = draft.InReplyTo,
                    References = draft.References != null && draft.References.Count > 0 ? draft.References : null,
                    AttachmentPaths = draft.AttachmentPaths != null && draft.AttachmentPaths.Count > 0 ? draft.AttachmentPaths : null,
                    IsReply = draft.IsReply,
                    SendAsPlaintextOnly = draft.SendAsPlaintextOnly,
                    SourceEmailUid = draft.SourceEmailUid,
                    SourceEmailFolder = draft.SourceEmailFolder.HasValue ? (int)draft.SourceEmailFolder.Value : null
                };

                byte[] utf8 = JsonSerializer.SerializeToUtf8Bytes(payload, PayloadJsonOptions);
                byte[] payloadEnc;
                try
                {
                    string aad = BuildDraftAad(draft.Id, draft.AccountId);
                    payloadEnc = MailDbCrypto.Encrypt(utf8, lease, aad, compress: true);
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(utf8);
                }

                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = @"
INSERT INTO drafts (
    id, account_id, origin, is_synced_server, server_uid, server_uid_validity,
    created_utc, updated_utc, key_id, payload_enc
) VALUES (
    @id, @acc, @origin, @synced, @suid, @suidv,
    @created, @updated, @key_id, @payload
)
ON CONFLICT(id) DO UPDATE SET
    account_id = excluded.account_id,
    origin = excluded.origin,
    is_synced_server = excluded.is_synced_server,
    server_uid = excluded.server_uid,
    server_uid_validity = excluded.server_uid_validity,
    updated_utc = excluded.updated_utc,
    key_id = excluded.key_id,
    payload_enc = excluded.payload_enc;";

                cmd.Parameters.AddWithValue("@id", draft.Id);
                cmd.Parameters.AddWithValue("@acc", draft.AccountId ?? string.Empty);
                cmd.Parameters.AddWithValue("@origin", (int)draft.Origin);
                cmd.Parameters.AddWithValue("@synced", draft.IsSyncedToServer ? 1 : 0);
                cmd.Parameters.AddWithValue("@suid", draft.ServerUid.HasValue ? (long)draft.ServerUid.Value : DBNull.Value);
                cmd.Parameters.AddWithValue("@suidv", draft.ServerUidValidity.HasValue ? (long)draft.ServerUidValidity.Value : DBNull.Value);
                cmd.Parameters.AddWithValue("@created", draft.CreatedUtc.ToUnixTimeMilliseconds());
                cmd.Parameters.AddWithValue("@updated", draft.UpdatedUtc.ToUnixTimeMilliseconds());
                cmd.Parameters.AddWithValue("@key_id", lease.ActiveKeyId);
                cmd.Parameters.AddWithValue("@payload", payloadEnc);
                cmd.ExecuteNonQuery();

                tx.Commit();
            });
        }

        public bool DeleteDraft(string draftId)
        {
            if (string.IsNullOrWhiteSpace(draftId) || !File.Exists(_dbFilePath)) return false;

            return ExecuteWithRetry(() =>
            {
                using var conn = OpenConnection();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "DELETE FROM drafts WHERE id = @id;";
                cmd.Parameters.AddWithValue("@id", draftId.Trim());
                return cmd.ExecuteNonQuery() > 0;
            });
        }

        private static MailDraft? ReadDraftFromReader(SqliteDataReader reader, MailDbKeyLease lease)
        {
            string id = reader.GetString(0);
            string accountId = reader.GetString(1);
            var origin = (DraftOrigin)reader.GetInt32(2);
            bool isSyncedServer = reader.GetInt64(3) != 0;
            uint? serverUid = reader.IsDBNull(4) ? null : unchecked((uint)reader.GetInt64(4));
            uint? serverUidValidity = reader.IsDBNull(5) ? null : unchecked((uint)reader.GetInt64(5));
            long createdMs = reader.GetInt64(6);
            long updatedMs = reader.GetInt64(7);
            byte[] payloadBlob = (byte[])reader[8];

            string aad = BuildDraftAad(id, accountId);
            if (!MailDbCrypto.TryDecrypt(payloadBlob, lease, aad, out byte[] jsonBytes, out _))
            {
                return null;
            }

            EncryptedDraftPayload? payload;
            try
            {
                payload = JsonSerializer.Deserialize<EncryptedDraftPayload>(jsonBytes, PayloadJsonOptions);
            }
            catch
            {
                return null;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(jsonBytes);
            }

            if (payload == null) return null;

            return new MailDraft
            {
                Id = id,
                AccountId = accountId,
                AccountName = payload.AccountName ?? string.Empty,
                AccountEmail = payload.AccountEmail ?? string.Empty,
                Origin = origin,
                CreatedBy = payload.CreatedBy ?? "ui",
                To = payload.To ?? string.Empty,
                Cc = payload.Cc ?? string.Empty,
                Bcc = payload.Bcc ?? string.Empty,
                Subject = payload.Subject ?? string.Empty,
                BodyMarkdown = payload.BodyMarkdown ?? string.Empty,
                InReplyTo = payload.InReplyTo,
                References = payload.References ?? new List<string>(),
                AttachmentPaths = payload.AttachmentPaths ?? new List<string>(),
                IsReply = payload.IsReply,
                SendAsPlaintextOnly = payload.SendAsPlaintextOnly,
                SourceEmailUid = payload.SourceEmailUid,
                SourceEmailFolder = payload.SourceEmailFolder.HasValue ? (MailFolderType)payload.SourceEmailFolder.Value : null,
                IsSyncedToServer = isSyncedServer,
                ServerUid = serverUid,
                ServerUidValidity = serverUidValidity,
                CreatedUtc = DateTimeOffset.FromUnixTimeMilliseconds(createdMs),
                UpdatedUtc = DateTimeOffset.FromUnixTimeMilliseconds(updatedMs)
            };
        }

        // ==========================================
        // Agent Activity Audit Trail
        // ==========================================

        public void LogAgentActivity(string source, string action, string? accountEmail, string outcome, string summary)
        {
            try
            {
                ExecuteWithRetry(() =>
                {
                    using var conn = OpenConnection();
                    using var tx = conn.BeginTransaction();

                    using (var cmd = conn.CreateCommand())
                    {
                        cmd.Transaction = tx;
                        cmd.CommandText = @"
INSERT INTO agent_activity (timestamp_utc, source, action, account_email, outcome, summary)
VALUES (@ts, @source, @action, @acc, @outcome, @summary);";
                        cmd.Parameters.AddWithValue("@ts", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                        cmd.Parameters.AddWithValue("@source", source ?? "cli");
                        cmd.Parameters.AddWithValue("@action", action ?? string.Empty);
                        cmd.Parameters.AddWithValue("@acc", (object?)accountEmail ?? DBNull.Value);
                        cmd.Parameters.AddWithValue("@outcome", outcome ?? "allowed");
                        cmd.Parameters.AddWithValue("@summary", summary ?? string.Empty);
                        cmd.ExecuteNonQuery();
                    }

                    using (var trimCmd = conn.CreateCommand())
                    {
                        trimCmd.Transaction = tx;
                        trimCmd.CommandText = @"
DELETE FROM agent_activity
WHERE id NOT IN (
    SELECT id FROM agent_activity ORDER BY id DESC LIMIT @max_rows
);";
                        trimCmd.Parameters.AddWithValue("@max_rows", MaxAgentActivityRows);
                        trimCmd.ExecuteNonQuery();
                    }

                    tx.Commit();
                });
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[MailDatabaseService] LogAgentActivity error: {ex.Message}");
            }
        }

        public List<AgentActivityEntry> GetRecentAgentActivity(int limit = 200)
        {
            var entries = new List<AgentActivityEntry>();
            if (!File.Exists(_dbFilePath)) return entries;

            limit = Math.Clamp(limit, 1, MaxAgentActivityRows);

            return ExecuteWithRetry(() =>
            {
                entries.Clear();
                using var conn = OpenConnection();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = @"
SELECT id, timestamp_utc, source, action, account_email, outcome, summary
FROM agent_activity
ORDER BY id DESC
LIMIT @limit;";
                cmd.Parameters.AddWithValue("@limit", limit);

                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    entries.Add(new AgentActivityEntry
                    {
                        Id = reader.GetInt64(0),
                        TimestampUtc = DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(1)),
                        Source = reader.GetString(2),
                        Action = reader.GetString(3),
                        AccountEmail = reader.IsDBNull(4) ? null : reader.GetString(4),
                        Outcome = reader.GetString(5),
                        Summary = reader.GetString(6)
                    });
                }

                return entries;
            });
        }

        public void ClearAgentActivity()
        {
            if (!File.Exists(_dbFilePath)) return;

            ExecuteWithRetry(() =>
            {
                using var conn = OpenConnection();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "DELETE FROM agent_activity;";
                cmd.ExecuteNonQuery();
            });
        }

        // ==========================================
        // db_meta & V2 Send Approval Queue
        // ==========================================

        public static string SendDoneEventName(string requestId) => $@"Local\KerkenezMail_SendDone_{requestId}";

        public static void SignalSendRequestDone(string requestId)
        {
            if (string.IsNullOrWhiteSpace(requestId)) return;
            try
            {
                if (EventWaitHandle.TryOpenExisting(SendDoneEventName(requestId), out var evt))
                {
                    using (evt)
                    {
                        evt.Set();
                    }
                }
            }
            catch { }
        }

        public string? GetDbMeta(string key)
        {
            if (string.IsNullOrWhiteSpace(key) || !File.Exists(_dbFilePath)) return null;

            return ExecuteWithRetry(() =>
            {
                using var conn = OpenConnection();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT value FROM db_meta WHERE key = @key LIMIT 1;";
                cmd.Parameters.AddWithValue("@key", key);
                object? res = cmd.ExecuteScalar();
                return res != null && res != DBNull.Value ? Convert.ToString(res) : null;
            });
        }

        public void SetDbMeta(string key, string? value)
        {
            if (string.IsNullOrWhiteSpace(key)) return;

            ExecuteWithRetry(() =>
            {
                using var conn = OpenConnection();
                using var cmd = conn.CreateCommand();
                if (value == null)
                {
                    cmd.CommandText = "DELETE FROM db_meta WHERE key = @key;";
                    cmd.Parameters.AddWithValue("@key", key);
                }
                else
                {
                    cmd.CommandText = "INSERT OR REPLACE INTO db_meta(key, value) VALUES(@key, @val);";
                    cmd.Parameters.AddWithValue("@key", key);
                    cmd.Parameters.AddWithValue("@val", value);
                }
                cmd.ExecuteNonQuery();
            });
        }

        public DateTimeOffset? GetAgentSendPausedUntilUtc()
        {
            string? raw = GetDbMeta("agent_send_paused_until_utc");
            if (string.IsNullOrWhiteSpace(raw)) return null;
            if (long.TryParse(raw, out long ms))
            {
                return DateTimeOffset.FromUnixTimeMilliseconds(ms);
            }
            if (DateTimeOffset.TryParse(raw, out var dto))
            {
                return dto.ToUniversalTime();
            }
            return null;
        }

        public void ClearAgentSendPause()
        {
            SetDbMeta("agent_send_paused_until_utc", null);
        }

        private static string BuildSendRequestAad(string requestId, string accountId) => $"sendreq|{requestId}|{accountId}";

        public void InsertSendRequest(AgentSendRequest req)
        {
            if (req == null) throw new ArgumentNullException(nameof(req));
            if (string.IsNullOrWhiteSpace(req.Id)) req.Id = Guid.NewGuid().ToString("N");
            if (req.CreatedUtc == default) req.CreatedUtc = DateTimeOffset.UtcNow;
            if (req.ExpiresUtc == default) req.ExpiresUtc = req.CreatedUtc.AddMinutes(2);

            ExecuteWithRetry(() =>
            {
                using var lease = _keyVault.AcquireKeyLease(createIfMissing: true);
                using var conn = OpenConnection();
                using var tx = conn.BeginTransaction();

                var payload = new EncryptedSendRequestPayload
                {
                    AccountName = req.AccountName ?? string.Empty,
                    AccountEmail = req.AccountEmail ?? string.Empty,
                    To = req.To ?? string.Empty,
                    Cc = req.Cc ?? string.Empty,
                    Bcc = req.Bcc ?? string.Empty,
                    Subject = req.Subject ?? string.Empty,
                    BodyMarkdown = req.BodyMarkdown ?? string.Empty,
                    InReplyTo = req.InReplyTo,
                    References = req.References != null && req.References.Count > 0 ? req.References : null,
                    IsReply = req.IsReply,
                    SendAsPlaintextOnly = req.SendAsPlaintextOnly,
                    Attachments = req.Attachments != null && req.Attachments.Count > 0 ? req.Attachments : null,
                    SourceDraftId = req.SourceDraftId
                };

                byte[] utf8 = JsonSerializer.SerializeToUtf8Bytes(payload, PayloadJsonOptions);
                byte[] payloadEnc;
                try
                {
                    payloadEnc = MailDbCrypto.Encrypt(utf8, lease, BuildSendRequestAad(req.Id, req.AccountId), compress: true);
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(utf8);
                }

                using (var cmd = conn.CreateCommand())
                {
                    cmd.Transaction = tx;
                    cmd.CommandText = @"
INSERT INTO send_requests (
    id, account_id, source, status, requires_ext_att_approval, recipient_count,
    created_utc, expires_utc, resolved_utc, draft_id, result_message, key_id, payload_enc
) VALUES (
    @id, @acc, @source, @status, @ext_att, @rec_cnt,
    @created, @expires, @resolved, @draft_id, @msg, @key_id, @payload
);";
                    cmd.Parameters.AddWithValue("@id", req.Id);
                    cmd.Parameters.AddWithValue("@acc", req.AccountId ?? string.Empty);
                    cmd.Parameters.AddWithValue("@source", req.Source ?? "mcp");
                    cmd.Parameters.AddWithValue("@status", (int)req.Status);
                    cmd.Parameters.AddWithValue("@ext_att", req.RequiresExternalAttachmentApproval ? 1 : 0);
                    cmd.Parameters.AddWithValue("@rec_cnt", req.RecipientCount);
                    cmd.Parameters.AddWithValue("@created", req.CreatedUtc.ToUnixTimeMilliseconds());
                    cmd.Parameters.AddWithValue("@expires", req.ExpiresUtc.ToUnixTimeMilliseconds());
                    cmd.Parameters.AddWithValue("@resolved", req.ResolvedUtc.HasValue ? req.ResolvedUtc.Value.ToUnixTimeMilliseconds() : DBNull.Value);
                    cmd.Parameters.AddWithValue("@draft_id", (object?)req.SavedDraftId ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("@msg", (object?)req.ResultMessage ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("@key_id", lease.ActiveKeyId);
                    cmd.Parameters.AddWithValue("@payload", payloadEnc);
                    cmd.ExecuteNonQuery();
                }

                // Prune terminal send_requests past MaxSendRequestHistoryRows
                using (var pruneCmd = conn.CreateCommand())
                {
                    pruneCmd.Transaction = tx;
                    pruneCmd.CommandText = @"
DELETE FROM send_requests
WHERE status != 0 AND id NOT IN (
    SELECT id FROM send_requests ORDER BY created_utc DESC LIMIT @max_rows
);";
                    pruneCmd.Parameters.AddWithValue("@max_rows", MaxSendRequestHistoryRows);
                    pruneCmd.ExecuteNonQuery();
                }

                tx.Commit();
            });
        }

        public AgentSendRequest? GetSendRequest(string requestId)
        {
            if (string.IsNullOrWhiteSpace(requestId) || !File.Exists(_dbFilePath)) return null;

            return ExecuteWithRetry(() =>
            {
                using var lease = _keyVault.AcquireKeyLease(createIfMissing: false);
                if (!lease.HasKeys) return null;

                using var conn = OpenConnection();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = @"
SELECT id, account_id, source, status, requires_ext_att_approval, recipient_count,
       created_utc, expires_utc, resolved_utc, draft_id, result_message, payload_enc
FROM send_requests
WHERE id = @id
LIMIT 1;";
                cmd.Parameters.AddWithValue("@id", requestId.Trim());

                using var reader = cmd.ExecuteReader();
                if (!reader.Read()) return null;

                return ReadSendRequestFromReader(reader, lease);
            });
        }

        public List<AgentSendRequest> GetPendingSendRequests()
        {
            var list = new List<AgentSendRequest>();
            if (!File.Exists(_dbFilePath)) return list;

            return ExecuteWithRetry(() =>
            {
                list.Clear();
                using var lease = _keyVault.AcquireKeyLease(createIfMissing: false);
                if (!lease.HasKeys) return list;

                using var conn = OpenConnection();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = @"
SELECT id, account_id, source, status, requires_ext_att_approval, recipient_count,
       created_utc, expires_utc, resolved_utc, draft_id, result_message, payload_enc
FROM send_requests
WHERE status = @pending
ORDER BY created_utc ASC;";
                cmd.Parameters.AddWithValue("@pending", (int)SendRequestStatus.PendingApproval);

                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    var req = ReadSendRequestFromReader(reader, lease);
                    if (req != null) list.Add(req);
                }
                return list;
            });
        }

        public int CountPendingSendRequests()
        {
            if (!File.Exists(_dbFilePath)) return 0;

            return ExecuteWithRetry(() =>
            {
                using var conn = OpenConnection();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT COUNT(*) FROM send_requests WHERE status = @pending;";
                cmd.Parameters.AddWithValue("@pending", (int)SendRequestStatus.PendingApproval);
                return Convert.ToInt32(cmd.ExecuteScalar() ?? 0);
            });
        }

        public int CountSentRequestsSince(DateTimeOffset sinceUtc)
        {
            if (!File.Exists(_dbFilePath)) return 0;

            return ExecuteWithRetry(() =>
            {
                using var conn = OpenConnection();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = @"
SELECT COUNT(*) FROM send_requests
WHERE created_utc >= @since AND status IN (1, 2, 8);";
                cmd.Parameters.AddWithValue("@since", sinceUtc.ToUnixTimeMilliseconds());
                return Convert.ToInt32(cmd.ExecuteScalar() ?? 0);
            });
        }

        public bool TryClaimSendRequestForSending(string requestId, DateTimeOffset nowUtc)
        {
            if (string.IsNullOrWhiteSpace(requestId) || !File.Exists(_dbFilePath)) return false;

            return ExecuteWithRetry(() =>
            {
                using var conn = OpenConnection();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = @"
UPDATE send_requests
SET status = @sending
WHERE id = @id AND status = @pending AND expires_utc > @now;";
                cmd.Parameters.AddWithValue("@sending", (int)SendRequestStatus.ApprovedSending);
                cmd.Parameters.AddWithValue("@pending", (int)SendRequestStatus.PendingApproval);
                cmd.Parameters.AddWithValue("@id", requestId.Trim());
                cmd.Parameters.AddWithValue("@now", nowUtc.ToUnixTimeMilliseconds());
                return cmd.ExecuteNonQuery() == 1;
            });
        }

        public void UpdateSendRequestResolution(
            string requestId,
            SendRequestStatus status,
            string? resultMessage,
            string? savedDraftId = null)
        {
            if (string.IsNullOrWhiteSpace(requestId) || !File.Exists(_dbFilePath)) return;

            ExecuteWithRetry(() =>
            {
                using var conn = OpenConnection();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = @"
UPDATE send_requests
SET status = @status,
    resolved_utc = @resolved,
    result_message = @msg,
    draft_id = COALESCE(@draft_id, draft_id)
WHERE id = @id;";
                cmd.Parameters.AddWithValue("@status", (int)status);
                cmd.Parameters.AddWithValue("@resolved", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                cmd.Parameters.AddWithValue("@msg", (object?)resultMessage ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@draft_id", (object?)savedDraftId ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@id", requestId.Trim());
                cmd.ExecuteNonQuery();
            });
        }

        public int ExpireStalePendingSendRequests(DateTimeOffset nowUtc)
        {
            if (!File.Exists(_dbFilePath)) return 0;

            var expiredIds = new List<string>();
            int count = ExecuteWithRetry(() =>
            {
                using var lease = _keyVault.AcquireKeyLease(createIfMissing: false);
                if (!lease.HasKeys) return 0;

                using var conn = OpenConnection();
                using var tx = conn.BeginTransaction();

                var stale = new List<AgentSendRequest>();
                using (var selCmd = conn.CreateCommand())
                {
                    selCmd.Transaction = tx;
                    selCmd.CommandText = @"
SELECT id, account_id, source, status, requires_ext_att_approval, recipient_count,
       created_utc, expires_utc, resolved_utc, draft_id, result_message, payload_enc
FROM send_requests
WHERE status = @pending AND expires_utc <= @now;";
                    selCmd.Parameters.AddWithValue("@pending", (int)SendRequestStatus.PendingApproval);
                    selCmd.Parameters.AddWithValue("@now", nowUtc.ToUnixTimeMilliseconds());

                    using var r = selCmd.ExecuteReader();
                    while (r.Read())
                    {
                        var req = ReadSendRequestFromReader(r, lease);
                        if (req != null) stale.Add(req);
                    }
                }

                if (stale.Count == 0)
                {
                    tx.Commit();
                    return 0;
                }

                foreach (var req in stale)
                {
                    var draft = BuildAgentDraftFromSendRequest(req, "kmail-timeout");
                    UpsertDraftInternal(conn, tx, lease, draft);

                    using (var updCmd = conn.CreateCommand())
                    {
                        updCmd.Transaction = tx;
                        updCmd.CommandText = @"
UPDATE send_requests
SET status = @status,
    resolved_utc = @resolved,
    draft_id = @draft_id,
    result_message = @msg
WHERE id = @id;";
                        updCmd.Parameters.AddWithValue("@status", (int)SendRequestStatus.TimedOut);
                        updCmd.Parameters.AddWithValue("@resolved", nowUtc.ToUnixTimeMilliseconds());
                        updCmd.Parameters.AddWithValue("@draft_id", draft.Id);
                        updCmd.Parameters.AddWithValue("@msg", "Approval timed out; saved as an agent draft for review.");
                        updCmd.Parameters.AddWithValue("@id", req.Id);
                        updCmd.ExecuteNonQuery();
                    }

                    using (var actCmd = conn.CreateCommand())
                    {
                        actCmd.Transaction = tx;
                        actCmd.CommandText = @"
INSERT INTO agent_activity (timestamp_utc, source, action, account_email, outcome, summary)
VALUES (@ts, @source, 'send_timeout', @acc, 'denied', @summary);";
                        actCmd.Parameters.AddWithValue("@ts", nowUtc.ToUnixTimeMilliseconds());
                        actCmd.Parameters.AddWithValue("@source", req.Source);
                        actCmd.Parameters.AddWithValue("@acc", (object?)req.AccountEmail ?? DBNull.Value);
                        actCmd.Parameters.AddWithValue("@summary", $"Send request {req.Id} timed out; saved draft {draft.Id}");
                        actCmd.ExecuteNonQuery();
                    }

                    expiredIds.Add(req.Id);
                }

                tx.Commit();
                return stale.Count;
            });

            if (count > 0)
            {
                SignalExternalChange();
                foreach (var id in expiredIds)
                {
                    SignalSendRequestDone(id);
                }
            }

            return count;
        }

        public List<string> RejectAllPendingSendRequestsAndPause(TimeSpan pauseDuration, string reason)
        {
            var rejectedIds = new List<string>();
            if (!File.Exists(_dbFilePath)) return rejectedIds;

            DateTimeOffset now = DateTimeOffset.UtcNow;
            DateTimeOffset pausedUntil = now.Add(pauseDuration);

            ExecuteWithRetry(() =>
            {
                using var conn = OpenConnection();
                using var tx = conn.BeginTransaction();

                using (var selCmd = conn.CreateCommand())
                {
                    selCmd.Transaction = tx;
                    selCmd.CommandText = "SELECT id FROM send_requests WHERE status = @pending;";
                    selCmd.Parameters.AddWithValue("@pending", (int)SendRequestStatus.PendingApproval);
                    using var r = selCmd.ExecuteReader();
                    while (r.Read())
                    {
                        rejectedIds.Add(r.GetString(0));
                    }
                }

                using (var updCmd = conn.CreateCommand())
                {
                    updCmd.Transaction = tx;
                    updCmd.CommandText = @"
UPDATE send_requests
SET status = @rejected,
    resolved_utc = @resolved,
    result_message = @msg
WHERE status = @pending;";
                    updCmd.Parameters.AddWithValue("@rejected", (int)SendRequestStatus.Rejected);
                    updCmd.Parameters.AddWithValue("@pending", (int)SendRequestStatus.PendingApproval);
                    updCmd.Parameters.AddWithValue("@resolved", now.ToUnixTimeMilliseconds());
                    updCmd.Parameters.AddWithValue("@msg", reason);
                    updCmd.ExecuteNonQuery();
                }

                using (var metaCmd = conn.CreateCommand())
                {
                    metaCmd.Transaction = tx;
                    metaCmd.CommandText = "INSERT OR REPLACE INTO db_meta(key, value) VALUES('agent_send_paused_until_utc', @val);";
                    metaCmd.Parameters.AddWithValue("@val", pausedUntil.ToUnixTimeMilliseconds().ToString());
                    metaCmd.ExecuteNonQuery();
                }

                using (var actCmd = conn.CreateCommand())
                {
                    actCmd.Transaction = tx;
                    actCmd.CommandText = @"
INSERT INTO agent_activity (timestamp_utc, source, action, account_email, outcome, summary)
VALUES (@ts, 'ui', 'reject_all_pause', NULL, 'denied', @summary);";
                    actCmd.Parameters.AddWithValue("@ts", now.ToUnixTimeMilliseconds());
                    actCmd.Parameters.AddWithValue("@summary", $"Rejected {rejectedIds.Count} pending send(s) and paused agent sending until {pausedUntil.LocalDateTime:HH:mm:ss}");
                    actCmd.ExecuteNonQuery();
                }

                tx.Commit();
            });

            SignalExternalChange();
            foreach (var id in rejectedIds)
            {
                SignalSendRequestDone(id);
            }

            return rejectedIds;
        }

        public static MailDraft BuildAgentDraftFromSendRequest(AgentSendRequest req, string createdBy)
        {
            return new MailDraft
            {
                Id = !string.IsNullOrWhiteSpace(req.SourceDraftId) ? req.SourceDraftId : Guid.NewGuid().ToString("N"),
                AccountId = req.AccountId,
                AccountName = req.AccountName,
                AccountEmail = req.AccountEmail,
                Origin = DraftOrigin.Agent,
                CreatedBy = createdBy,
                To = req.To,
                Cc = req.Cc,
                Bcc = req.Bcc,
                Subject = req.Subject,
                BodyMarkdown = req.BodyMarkdown,
                InReplyTo = req.InReplyTo,
                References = req.References != null ? new List<string>(req.References) : new List<string>(),
                AttachmentPaths = req.Attachments != null ? req.Attachments.Select(a => a.FilePath).ToList() : new List<string>(),
                IsReply = req.IsReply,
                SendAsPlaintextOnly = req.SendAsPlaintextOnly
            };
        }

        private void UpsertDraftInternal(SqliteConnection conn, SqliteTransaction tx, MailDbKeyLease lease, MailDraft draft)
        {
            if (string.IsNullOrWhiteSpace(draft.Id)) draft.Id = Guid.NewGuid().ToString("N");
            if (draft.CreatedUtc == default) draft.CreatedUtc = DateTimeOffset.UtcNow;
            draft.UpdatedUtc = DateTimeOffset.UtcNow;

            var payload = new EncryptedDraftPayload
            {
                AccountName = draft.AccountName ?? string.Empty,
                AccountEmail = draft.AccountEmail ?? string.Empty,
                CreatedBy = string.IsNullOrWhiteSpace(draft.CreatedBy) ? "ui" : draft.CreatedBy,
                To = draft.To ?? string.Empty,
                Cc = draft.Cc ?? string.Empty,
                Bcc = draft.Bcc ?? string.Empty,
                Subject = draft.Subject ?? string.Empty,
                BodyMarkdown = draft.BodyMarkdown ?? string.Empty,
                InReplyTo = draft.InReplyTo,
                References = draft.References != null && draft.References.Count > 0 ? draft.References : null,
                AttachmentPaths = draft.AttachmentPaths != null && draft.AttachmentPaths.Count > 0 ? draft.AttachmentPaths : null,
                IsReply = draft.IsReply,
                SendAsPlaintextOnly = draft.SendAsPlaintextOnly,
                SourceEmailUid = draft.SourceEmailUid,
                SourceEmailFolder = draft.SourceEmailFolder.HasValue ? (int)draft.SourceEmailFolder.Value : null
            };

            byte[] utf8 = JsonSerializer.SerializeToUtf8Bytes(payload, PayloadJsonOptions);
            byte[] payloadEnc;
            try
            {
                payloadEnc = MailDbCrypto.Encrypt(utf8, lease, BuildDraftAad(draft.Id, draft.AccountId), compress: true);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(utf8);
            }

            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = @"
INSERT INTO drafts (
    id, account_id, origin, is_synced_server, server_uid, server_uid_validity,
    created_utc, updated_utc, key_id, payload_enc
) VALUES (
    @id, @acc, @origin, @synced, @suid, @suidv,
    @created, @updated, @key_id, @payload
)
ON CONFLICT(id) DO UPDATE SET
    account_id = excluded.account_id,
    origin = excluded.origin,
    is_synced_server = excluded.is_synced_server,
    server_uid = excluded.server_uid,
    server_uid_validity = excluded.server_uid_validity,
    updated_utc = excluded.updated_utc,
    key_id = excluded.key_id,
    payload_enc = excluded.payload_enc;";
            cmd.Parameters.AddWithValue("@id", draft.Id);
            cmd.Parameters.AddWithValue("@acc", draft.AccountId ?? string.Empty);
            cmd.Parameters.AddWithValue("@origin", (int)draft.Origin);
            cmd.Parameters.AddWithValue("@synced", draft.IsSyncedToServer ? 1 : 0);
            cmd.Parameters.AddWithValue("@suid", draft.ServerUid.HasValue ? (long)draft.ServerUid.Value : DBNull.Value);
            cmd.Parameters.AddWithValue("@suidv", draft.ServerUidValidity.HasValue ? (long)draft.ServerUidValidity.Value : DBNull.Value);
            cmd.Parameters.AddWithValue("@created", draft.CreatedUtc.ToUnixTimeMilliseconds());
            cmd.Parameters.AddWithValue("@updated", draft.UpdatedUtc.ToUnixTimeMilliseconds());
            cmd.Parameters.AddWithValue("@key_id", lease.ActiveKeyId);
            cmd.Parameters.AddWithValue("@payload", payloadEnc);
            cmd.ExecuteNonQuery();
        }

        private static AgentSendRequest? ReadSendRequestFromReader(SqliteDataReader reader, MailDbKeyLease lease)
        {
            string id = reader.GetString(0);
            string accountId = reader.GetString(1);
            string source = reader.GetString(2);
            var status = (SendRequestStatus)reader.GetInt32(3);
            bool reqExtAtt = reader.GetInt64(4) != 0;
            int recCount = reader.GetInt32(5);
            long createdMs = reader.GetInt64(6);
            long expiresMs = reader.GetInt64(7);
            DateTimeOffset? resolvedUtc = reader.IsDBNull(8) ? null : DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(8));
            string? draftId = reader.IsDBNull(9) ? null : reader.GetString(9);
            string? msg = reader.IsDBNull(10) ? null : reader.GetString(10);
            byte[] blob = (byte[])reader[11];

            if (!MailDbCrypto.TryDecrypt(blob, lease, BuildSendRequestAad(id, accountId), out byte[] jsonBytes, out _))
            {
                return null;
            }

            EncryptedSendRequestPayload? payload;
            try
            {
                payload = JsonSerializer.Deserialize<EncryptedSendRequestPayload>(jsonBytes, PayloadJsonOptions);
            }
            catch
            {
                return null;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(jsonBytes);
            }

            if (payload == null) return null;

            return new AgentSendRequest
            {
                Id = id,
                AccountId = accountId,
                AccountName = payload.AccountName ?? string.Empty,
                AccountEmail = payload.AccountEmail ?? string.Empty,
                Source = source,
                Status = status,
                To = payload.To ?? string.Empty,
                Cc = payload.Cc ?? string.Empty,
                Bcc = payload.Bcc ?? string.Empty,
                Subject = payload.Subject ?? string.Empty,
                BodyMarkdown = payload.BodyMarkdown ?? string.Empty,
                InReplyTo = payload.InReplyTo,
                References = payload.References ?? new List<string>(),
                IsReply = payload.IsReply,
                SendAsPlaintextOnly = payload.SendAsPlaintextOnly,
                Attachments = payload.Attachments ?? new List<OutboundAttachmentSnapshot>(),
                RequiresExternalAttachmentApproval = reqExtAtt,
                RecipientCount = recCount,
                SourceDraftId = payload.SourceDraftId,
                CreatedUtc = DateTimeOffset.FromUnixTimeMilliseconds(createdMs),
                ExpiresUtc = DateTimeOffset.FromUnixTimeMilliseconds(expiresMs),
                ResolvedUtc = resolvedUtc,
                SavedDraftId = draftId,
                ResultMessage = msg
            };
        }
    }
}
