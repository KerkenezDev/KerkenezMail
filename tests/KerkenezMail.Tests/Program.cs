using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using KerkenezMail.Models;
using KerkenezMail.Services;

namespace KerkenezMail.Tests
{
    internal static class Program
    {
        private static int _passed;
        private static int _failed;

        public static async Task<int> Main()
        {
            string testRoot = Path.Combine(Path.GetTempPath(), "KerkenezMailTests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(testRoot);

            // Isolate ConfigService static paths to temp directory before ConfigService type initializes
            Environment.SetEnvironmentVariable("KERKENEZ_MAIL_DATA_DIR", testRoot);

            try
            {
                RunTest("Schema v1 -> v2 migration, Drafts CRUD, Key Rotation & Activity Log", () => TestDatabaseMigrationAndRotation(testRoot));
                RunTest("AgentSettingsService DPAPI save/load round-trip", () => TestAgentSettingsDpapi(testRoot));
                RunTest("AgentPolicyService enforcement & attachment sanitization", TestPolicyChecks);
                await RunTestAsync("KmailAgentService end-to-end isolation, search, draft ownership & audit", () => TestKmailAgentEndToEndAsync(testRoot));
                RunTest("V2 Schema v2 -> v3 migration, Send Queue Key Rotation, Atomic Claim & Expiry", () => TestSchemaV2ToV3AndSendQueueRotation(testRoot));
                RunTest("V2 Spoof-proof allowlist, two-tier attachments & EvaluateSendRequest matrix", () => TestV2SendPolicyMatrix(testRoot));
                await RunTestAsync("V2 KmailAgentService.SendEmailAsync, Lock Auto-Reject, GetSendStatus & Pause", () => TestV2AgentSendFlowAsync(testRoot));
                RunTest("KT-102 SHA-256 manifest parsing, file verification & no embedded kmail.exe", () => TestKmailInstallerVerification(testRoot));
                RunTest("KT-13 Schema v3 -> v4 migration, pending_read_marks CRUD, unread counts & AppSettings migration", () => TestReadStatusSyncAndSchemaV4(testRoot));
                RunTest("KT-194 KerkenezEngine defaults, healing, bundle.json sampling, update check & atomic zip install", () => TestKerkenezEngineIntegration(testRoot));

                Console.WriteLine();
                Console.WriteLine($"Tests completed: {_passed} passed, {_failed} failed.");
                return _failed == 0 ? 0 : 1;
            }
            finally
            {
                try { MailDatabaseService.ReleaseNativePools(); } catch { }
                try { if (Directory.Exists(testRoot)) Directory.Delete(testRoot, recursive: true); } catch { }
            }
        }

        private static void RunTest(string name, Action test)
        {
            try
            {
                test();
                _passed++;
                Console.WriteLine($"[PASS] {name}");
            }
            catch (Exception ex)
            {
                _failed++;
                Console.Error.WriteLine($"[FAIL] {name}: {ex}");
            }
        }

        private static async Task RunTestAsync(string name, Func<Task> test)
        {
            try
            {
                await test();
                _passed++;
                Console.WriteLine($"[PASS] {name}");
            }
            catch (Exception ex)
            {
                _failed++;
                Console.Error.WriteLine($"[FAIL] {name}: {ex}");
            }
        }

        private static void Assert(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException("Assertion failed: " + message);
        }

        private static void TestDatabaseMigrationAndRotation(string root)
        {
            string subDir = Path.Combine(root, "db_v1");
            Directory.CreateDirectory(subDir);
            string dbPath = Path.Combine(subDir, "mailcache.db");
            string keyPath = Path.Combine(subDir, "dbkey.dat");

            // Seed a Schema v1 SQLite DB directly
            using (var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString()))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = @"
CREATE TABLE db_meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
CREATE TABLE emails (
    id INTEGER PRIMARY KEY AUTOINCREMENT, account_id TEXT NOT NULL, folder INTEGER NOT NULL,
    uid INTEGER NOT NULL, uid_validity INTEGER NOT NULL DEFAULT 0, date_utc INTEGER NOT NULL,
    is_read INTEGER NOT NULL DEFAULT 0, is_archived INTEGER NOT NULL DEFAULT 0,
    is_mailing_list INTEGER NOT NULL DEFAULT 0, has_newsletter_footer INTEGER NOT NULL DEFAULT 0,
    priority INTEGER NULL, summary_state INTEGER NOT NULL DEFAULT 0, has_attachments INTEGER NOT NULL DEFAULT 0,
    has_full_body INTEGER NOT NULL DEFAULT 0, key_id INTEGER NOT NULL, envelope_enc BLOB NOT NULL,
    body_enc BLOB NULL, cached_utc INTEGER NOT NULL, notified_utc INTEGER NULL,
    UNIQUE(account_id, folder, uid)
);
CREATE TABLE folder_sync_state (
    account_id TEXT NOT NULL, folder INTEGER NOT NULL, uid_validity INTEGER NOT NULL DEFAULT 0,
    last_synced_utc INTEGER NOT NULL, unread_count INTEGER NOT NULL DEFAULT 0,
    PRIMARY KEY(account_id, folder)
);
INSERT INTO db_meta(key, value) VALUES('schema_version', '1');
PRAGMA user_version = 1;";
                cmd.ExecuteNonQuery();
            }

            var vault = new MailDbKeyVaultService(keyPath);
            var db = new MailDatabaseService(dbPath, vault);

            // Insert an email + a draft (triggers schema v1 -> v2 upgrade)
            var acc = new EmailAccount { Id = "acc1", Name = "Work", Email = "work@example.com", IsEnabled = true };
            var email = new EmailItem
            {
                AccountId = acc.Id,
                AccountName = acc.Name,
                AccountEmail = acc.Email,
                Folder = MailFolderType.Inbox,
                UniqueId = 101,
                Subject = "Quarterly Plan",
                Sender = "boss@example.com",
                Date = DateTimeOffset.UtcNow,
                CleanBody = "Please review Q4 numbers.",
                DisplayBody = "Please review Q4 numbers.",
                RawBody = "Please review Q4 numbers.",
                IsBodyLoaded = true
            };
            db.UpsertEmail(email, retentionDays: 30);

            var draft = new MailDraft
            {
                Id = "d-rot-1",
                AccountId = acc.Id,
                AccountName = acc.Name,
                AccountEmail = acc.Email,
                Origin = DraftOrigin.Agent,
                CreatedBy = "kmail-mcp",
                To = "boss@example.com",
                Subject = "Re: Quarterly Plan",
                BodyMarkdown = "Looks good!"
            };
            db.UpsertDraft(draft);

            // Verify key rotation re-encrypts BOTH emails and drafts and retires key 1
            var (rotated, reencrypted) = db.RotateEncryptionKey(force: true, rotationDays: 30);
            Assert(rotated, "Expected key rotation to run.");
            Assert(reencrypted >= 2, $"Expected at least 2 re-encrypted rows (email + draft), got {reencrypted}.");

            var metaAfter = vault.GetMetadataOnly();
            Assert(metaAfter.ActiveKeyId == 2 && metaAfter.KeyCount == 1,
                $"Expected activeKeyId=2 and KeyCount=1 after retiring old key, got active={metaAfter.ActiveKeyId}, count={metaAfter.KeyCount}.");

            var loadedDraft = db.GetDraft("d-rot-1");
            Assert(loadedDraft != null && loadedDraft.BodyMarkdown == "Looks good!", "Draft corrupted or lost during key rotation.");

            var loadedEmail = db.GetEmailByUid(acc.Id, MailFolderType.Inbox, 101, acc, loadBody: true);
            Assert(loadedEmail != null && loadedEmail.CleanBody.Contains("Q4 numbers"), "Email corrupted or lost during key rotation.");

            db.LogAgentActivity("mcp", "create_draft", acc.Email, "allowed", "Created test draft");
            var logs = db.GetRecentAgentActivity(10);
            Assert(logs.Count == 1 && logs[0].Action == "create_draft", "Agent activity entry was not persisted.");
        }

        private static void TestAgentSettingsDpapi(string root)
        {
            string policyPath = Path.Combine(root, "policy-test.dat");
            var svc = new AgentSettingsService(policyPath);

            var defaults = svc.Load();
            Assert(!defaults.KmailEnabled && defaults.SendMode == AgentSendMode.DraftsOnly, "Default AgentSettings mismatch.");

            var updated = new AgentSettings
            {
                KmailEnabled = true,
                InstalledKmailVersion = "1.2.0",
                SendMode = AgentSendMode.PromptOnSend,
                AllowSafeIncomingAttachmentDownloads = true,
                MaxIncomingAttachmentSizeMb = 15,
                SyncDraftsToImap = true
            };
            updated.SetAccountPermission("acc1", allowReadAndDraft: true, allowSend: false);
            updated.SetAccountPermission("bank1", allowReadAndDraft: false, allowSend: false);

            Assert(svc.Save(updated), "Failed to save DPAPI policy file.");

            var reloaded = svc.Load();
            Assert(reloaded.KmailEnabled, "KmailEnabled failed round-trip.");
            Assert(reloaded.SendMode == AgentSendMode.PromptOnSend, "SendMode failed round-trip.");
            Assert(reloaded.AllowSafeIncomingAttachmentDownloads && reloaded.MaxIncomingAttachmentSizeMb == 15, "Attachment settings failed round-trip.");
            Assert(reloaded.SyncDraftsToImap, "SyncDraftsToImap failed round-trip.");
            Assert(!reloaded.GetAccountPermission("bank1").AllowReadAndDraft, "Per-account read permission failed round-trip.");
            Assert(!reloaded.GetAccountPermission("acc1").AllowSend, "Per-account send permission failed round-trip.");
        }

        private static void TestPolicyChecks()
        {
            var disabled = new AgentSettings { KmailEnabled = false };
            Assert(!AgentPolicyService.CheckKmailEnabled(disabled).Allowed, "Disabled kmail must be denied.");

            var enabled = new AgentSettings { KmailEnabled = true, AllowSafeIncomingAttachmentDownloads = true, MaxIncomingAttachmentSizeMb = 5 };
            enabled.SetAccountPermission("hidden", allowReadAndDraft: false, allowSend: false);

            var hiddenAcc = new EmailAccount { Id = "hidden", Email = "bank@example.com", IsEnabled = true };
            Assert(!AgentPolicyService.CheckAccountReadAccess(enabled, hiddenAcc).Allowed, "Account with AllowReadAndDraft=false must be denied.");

            var workAcc = new EmailAccount { Id = "work", Email = "work@example.com", IsEnabled = true };
            var userDraft = new MailDraft { Id = "u1", AccountId = "work", Origin = DraftOrigin.User };
            var agentDraft = new MailDraft { Id = "a1", AccountId = "work", Origin = DraftOrigin.Agent };
            Assert(!AgentPolicyService.CheckDraftMutationAccess(enabled, workAcc, userDraft).Allowed, "Manual user draft mutation must be denied.");
            Assert(AgentPolicyService.CheckDraftMutationAccess(enabled, workAcc, agentDraft).Allowed, "Agent draft mutation must be allowed.");

            Assert(!AgentPolicyService.CheckTriageAction("delete_permanently", MailFolderType.Inbox).Allowed, "Permanent delete must be denied.");
            Assert(!AgentPolicyService.CheckTriageAction("expunge", MailFolderType.Inbox).Allowed, "Expunge must be denied.");
            Assert(!AgentPolicyService.CheckTriageAction("move_to_trash", MailFolderType.Trash).Allowed, "move_to_trash from Trash must be denied.");
            Assert(AgentPolicyService.CheckTriageAction("move_to_trash", MailFolderType.Inbox).Allowed, "move_to_trash from Inbox must be allowed.");

            Assert(AgentPolicyService.CheckIncomingAttachmentDownload(enabled, "invoice.pdf", 1024).Allowed, ".pdf under cap must be allowed.");
            Assert(AgentPolicyService.CheckIncomingAttachmentDownload(enabled, "notes.txt", 1024).Allowed, ".txt under cap must be allowed.");
            Assert(!AgentPolicyService.CheckIncomingAttachmentDownload(enabled, "payload.exe", 1024).Allowed, ".exe must be blocked.");
            Assert(!AgentPolicyService.CheckIncomingAttachmentDownload(enabled, "invoice.pdf.exe", 1024).Allowed, "Double extension .pdf.exe must be blocked.");
            Assert(!AgentPolicyService.CheckIncomingAttachmentDownload(enabled, "script.ps1", 1024).Allowed, ".ps1 must be blocked.");
            Assert(!AgentPolicyService.CheckIncomingAttachmentDownload(enabled, "archive.zip", 1024).Allowed, ".zip must be blocked.");
            Assert(!AgentPolicyService.CheckIncomingAttachmentDownload(enabled, "huge.pdf", 6L * 1024 * 1024).Allowed, "Oversized file must be blocked.");

            string sanitized = AgentPolicyService.SanitizeSafeFileName(@"..\..\evil\invoice?.pdf");
            Assert(!sanitized.Contains("..") && !sanitized.Contains('\\') && !sanitized.Contains('/'), $"Filename sanitization failed: '{sanitized}'.");

            Assert(!AgentPolicyService.CheckSendPermissionV1().Allowed, "Direct send must be denied in V1.");
        }

        private static async Task TestKmailAgentEndToEndAsync(string root)
        {
            var config = new ConfigService();
            var workAcc = new EmailAccount { Id = "work1", Name = "Work", Email = "work@example.com", AppPassword = "secret-password-123", IsEnabled = true };
            var bankAcc = new EmailAccount { Id = "bank1", Name = "Bank", Email = "bank@example.com", AppPassword = "bank-secret-password", IsEnabled = true };
            config.SaveAccounts(new List<EmailAccount> { workAcc, bankAcc });

            var agentSettingsSvc = new AgentSettingsService(ConfigService.AgentPolicyFilePath);
            var settings = new AgentSettings { KmailEnabled = true };
            settings.SetAccountPermission(workAcc.Id, allowReadAndDraft: true, allowSend: true);
            settings.SetAccountPermission(bankAcc.Id, allowReadAndDraft: false, allowSend: false);
            agentSettingsSvc.Save(settings);

            var db = new MailDatabaseService(ConfigService.MailDatabaseFilePath, new MailDbKeyVaultService(ConfigService.MailDbKeyFilePath));
            db.UpsertEmail(new EmailItem
            {
                AccountId = workAcc.Id,
                AccountName = workAcc.Name,
                AccountEmail = workAcc.Email,
                Folder = MailFolderType.Inbox,
                UniqueId = 55,
                Subject = "Release Roadmap",
                Sender = "pm@example.com",
                MessageId = "<msg-55@example.com>",
                Date = DateTimeOffset.UtcNow,
                CleanBody = "Let's ship Milestone 1.",
                DisplayBody = "Let's ship Milestone 1.",
                RawBody = "Let's ship Milestone 1.",
                IsBodyLoaded = true
            }, retentionDays: 30);

            // Seed a user-owned manual draft
            db.UpsertDraft(new MailDraft
            {
                Id = "manual-user-draft",
                AccountId = workAcc.Id,
                AccountName = workAcc.Name,
                AccountEmail = workAcc.Email,
                Origin = DraftOrigin.User,
                CreatedBy = "ui",
                To = "friend@example.com",
                Subject = "Personal",
                BodyMarkdown = "My manual draft"
            });

            var imap = new ImapService();
            var draftSvc = new DraftService(db, imap, agentSettingsSvc);
            var agent = new KmailAgentService(config, db, imap, agentSettingsSvc, draftSvc);

            // 1. Account listing hides bank1 and contains zero credential properties
            var accRes = agent.ListAccounts("mcp");
            Assert(accRes.Success && accRes.Data != null && accRes.Data.Count == 1 && accRes.Data[0].Id == "work1", "Unauthorized account bank1 should be hidden.");
            string accJson = System.Text.Json.JsonSerializer.Serialize(accRes.Data);
            Assert(!accJson.Contains("secret-password", StringComparison.OrdinalIgnoreCase), "Credentials leaked in ListAccounts!");

            // 2. Search & Read cached email
            var searchRes = await agent.SearchEmailsAsync("mcp", query: "Milestone", includeServer: false);
            Assert(searchRes.Success && searchRes.Data!.Count == 1 && searchRes.Data[0].Uid == 55, "Cached search failed.");

            var readRes = await agent.GetEmailAsync("mcp", workAcc.Email, 55, MailFolderType.Inbox, fetchFromServerIfMissing: false);
            Assert(readRes.Success && readRes.Data!.BodyText.Contains("Milestone 1"), "Cached GetEmail failed.");

            // 3. Create agent reply draft + update + delete
            var createRes = await agent.CreateDraftAsync("mcp", workAcc.Email, replyToUid: 55, bodyMarkdown: "Sounds great!");
            Assert(createRes.Success && createRes.Data != null && createRes.Data.IsReply && createRes.Data.InReplyTo == "<msg-55@example.com>", "Reply draft creation failed.");

            var updateRes = await agent.UpdateDraftAsync("mcp", createRes.Data!.Id, bodyMarkdown: "Updated reply body.");
            Assert(updateRes.Success && updateRes.Data!.BodyMarkdown == "Updated reply body.", "Agent draft update failed.");

            // 4. Manual user draft cannot be modified or deleted by agent
            var badUpdate = await agent.UpdateDraftAsync("mcp", "manual-user-draft", bodyMarkdown: "Hacked");
            Assert(!badUpdate.Success && badUpdate.PolicyDenied, "Agent was allowed to update a manual user draft!");

            var badDelete = await agent.DeleteDraftAsync("mcp", "manual-user-draft");
            Assert(!badDelete.Success && badDelete.PolicyDenied, "Agent was allowed to delete a manual user draft!");

            var delRes = await agent.DeleteDraftAsync("mcp", createRes.Data.Id);
            Assert(delRes.Success, "Agent draft delete failed.");

            // 5. Audit log recorded all operations
            var activity = db.GetRecentAgentActivity(50);
            Assert(activity.Any(a => a.Outcome == "denied" && a.Action == "delete_draft"), "Denied delete_draft was not logged.");
            Assert(activity.Any(a => a.Outcome == "allowed" && a.Action == "create_draft"), "Allowed create_draft was not logged.");
        }

        private static void TestSchemaV2ToV3AndSendQueueRotation(string root)
        {
            string subDir = Path.Combine(root, "db_v2");
            Directory.CreateDirectory(subDir);
            string dbPath = Path.Combine(subDir, "mailcache.db");
            string keyPath = Path.Combine(subDir, "dbkey.dat");

            using (var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString()))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = @"
CREATE TABLE db_meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
CREATE TABLE emails (
    id INTEGER PRIMARY KEY AUTOINCREMENT, account_id TEXT NOT NULL, folder INTEGER NOT NULL,
    uid INTEGER NOT NULL, uid_validity INTEGER NOT NULL DEFAULT 0, date_utc INTEGER NOT NULL,
    is_read INTEGER NOT NULL DEFAULT 0, is_archived INTEGER NOT NULL DEFAULT 0,
    is_mailing_list INTEGER NOT NULL DEFAULT 0, has_newsletter_footer INTEGER NOT NULL DEFAULT 0,
    priority INTEGER NULL, summary_state INTEGER NOT NULL DEFAULT 0, has_attachments INTEGER NOT NULL DEFAULT 0,
    has_full_body INTEGER NOT NULL DEFAULT 0, key_id INTEGER NOT NULL, envelope_enc BLOB NOT NULL,
    body_enc BLOB NULL, cached_utc INTEGER NOT NULL, notified_utc INTEGER NULL,
    UNIQUE(account_id, folder, uid)
);
CREATE TABLE folder_sync_state (
    account_id TEXT NOT NULL, folder INTEGER NOT NULL, uid_validity INTEGER NOT NULL DEFAULT 0,
    last_synced_utc INTEGER NOT NULL, unread_count INTEGER NOT NULL DEFAULT 0,
    PRIMARY KEY(account_id, folder)
);
CREATE TABLE drafts (
    id TEXT PRIMARY KEY, account_id TEXT NOT NULL, origin INTEGER NOT NULL DEFAULT 0,
    is_synced_server INTEGER NOT NULL DEFAULT 0, server_uid INTEGER NULL, server_uid_validity INTEGER NULL,
    created_utc INTEGER NOT NULL, updated_utc INTEGER NOT NULL, key_id INTEGER NOT NULL, payload_enc BLOB NOT NULL
);
CREATE TABLE agent_activity (
    id INTEGER PRIMARY KEY AUTOINCREMENT, timestamp_utc INTEGER NOT NULL, source TEXT NOT NULL,
    action TEXT NOT NULL, account_email TEXT NULL, outcome TEXT NOT NULL, summary TEXT NOT NULL
);
INSERT INTO db_meta(key, value) VALUES('schema_version', '2');
PRAGMA user_version = 2;";
                cmd.ExecuteNonQuery();
            }

            var vault = new MailDbKeyVaultService(keyPath);
            var db = new MailDatabaseService(dbPath, vault);

            var acc = new EmailAccount { Id = "acc_v3", Name = "Work", Email = "work@example.com", IsEnabled = true };
            db.UpsertEmail(new EmailItem
            {
                AccountId = acc.Id,
                AccountName = acc.Name,
                AccountEmail = acc.Email,
                Folder = MailFolderType.Inbox,
                UniqueId = 1,
                Subject = "Hello",
                Sender = "a@b.com",
                Date = DateTimeOffset.UtcNow,
                CleanBody = "Body",
                DisplayBody = "Body",
                RawBody = "Body",
                IsBodyLoaded = true
            }, 30);

            db.UpsertDraft(new MailDraft
            {
                Id = "draft_v3",
                AccountId = acc.Id,
                AccountName = acc.Name,
                AccountEmail = acc.Email,
                Origin = DraftOrigin.Agent,
                To = "x@y.com",
                Subject = "Draft",
                BodyMarkdown = "Draft body"
            });

            var now = DateTimeOffset.UtcNow;
            var pendingReq = new AgentSendRequest
            {
                Id = "req_claim_1",
                AccountId = acc.Id,
                AccountName = acc.Name,
                AccountEmail = acc.Email,
                Source = "mcp",
                Status = SendRequestStatus.PendingApproval,
                To = "alice@example.com",
                Subject = "Approval Test",
                BodyMarkdown = "Secret body",
                RecipientCount = 1,
                CreatedUtc = now,
                ExpiresUtc = now.AddMinutes(2)
            };
            db.InsertSendRequest(pendingReq);

            var staleReq = new AgentSendRequest
            {
                Id = "req_stale_1",
                AccountId = acc.Id,
                AccountName = acc.Name,
                AccountEmail = acc.Email,
                Source = "cli",
                Status = SendRequestStatus.PendingApproval,
                To = "stale@example.com",
                Subject = "Stale Subject",
                BodyMarkdown = "Stale Body",
                RecipientCount = 1,
                CreatedUtc = now.AddMinutes(-5),
                ExpiresUtc = now.AddMinutes(-1)
            };
            db.InsertSendRequest(staleReq);

            // Rotate key across emails, drafts, AND send_requests
            var (rotated, count) = db.RotateEncryptionKey(force: true, rotationDays: 30);
            Assert(rotated && count >= 4, $"Expected >= 4 rotated rows (email + draft + 2 send_requests), got {count}.");
            Assert(vault.GetMetadataOnly().KeyCount == 1 && vault.GetMetadataOnly().ActiveKeyId == 2, "Old key was not retired after rotating send_requests.");

            // Atomic claim: first succeeds, second returns false
            Assert(db.TryClaimSendRequestForSending("req_claim_1", now), "First atomic claim should succeed.");
            Assert(!db.TryClaimSendRequestForSending("req_claim_1", now), "Second atomic claim must fail.");

            // Stale expiry saves an agent draft and marks TimedOut
            int expired = db.ExpireStalePendingSendRequests(now);
            Assert(expired == 1, $"Expected 1 expired request, got {expired}.");
            var staleReloaded = db.GetSendRequest("req_stale_1");
            Assert(staleReloaded != null && staleReloaded.Status == SendRequestStatus.TimedOut && !string.IsNullOrWhiteSpace(staleReloaded.SavedDraftId),
                "Expired send request should be TimedOut with SavedDraftId.");
            var savedDraft = db.GetDraft(staleReloaded!.SavedDraftId!);
            Assert(savedDraft != null && savedDraft.Origin == DraftOrigin.Agent && savedDraft.BodyMarkdown == "Stale Body",
                "Timed-out request was not saved cleanly as an agent draft.");
        }

        private static void TestV2SendPolicyMatrix(string root)
        {
            string outbox = Path.Combine(root, "AgentOutbox");
            string evilSibling = Path.Combine(root, "AgentOutboxEvil");
            string outside = Path.Combine(root, "Outside");
            Directory.CreateDirectory(outbox);
            Directory.CreateDirectory(evilSibling);
            Directory.CreateDirectory(outside);

            string inOutboxFile = Path.Combine(outbox, "report.pdf");
            string evilPrefixFile = Path.Combine(evilSibling, "trap.txt");
            string outsideFile = Path.Combine(outside, "notes.txt");
            File.WriteAllText(inOutboxFile, "pdf");
            File.WriteAllText(evilPrefixFile, "trap");
            File.WriteAllText(outsideFile, "outside");

            // 1. Spoof-proof recipient parsing & allowlist matching
            var parsedSpoof = AgentPolicyService.ExtractRecipientEmails("\"ceo@good.com\" <attacker@evil.com>", null, null);
            Assert(parsedSpoof.Count == 1 && parsedSpoof[0] == "attacker@evil.com", $"Unexpected parsed spoof address: {string.Join(",", parsedSpoof)}");
            Assert(!AgentPolicyService.IsRecipientAllowlisted(parsedSpoof[0], new[] { "@good.com", "ceo@good.com" }), "Spoofed display name matched allowlist!");
            Assert(AgentPolicyService.IsRecipientAllowlisted("bob@good.com", new[] { "@good.com" }), "Domain allowlist failed for bob@good.com.");
            Assert(!AgentPolicyService.IsRecipientAllowlisted("bob@evilgood.com", new[] { "good.com" }), "evilgood.com must NOT match good.com.");

            var parsedDisplay = AgentPolicyService.ExtractRecipientEmails("Alice <alice@good.com>", null, null);
            Assert(parsedDisplay.Count == 1 && AgentPolicyService.IsRecipientAllowlisted(parsedDisplay[0], new[] { "alice@good.com" }), "Valid mailbox should match.");

            var acc = new EmailAccount { Id = "w1", Email = "me@work.com", IsEnabled = true };
            var now = DateTimeOffset.UtcNow;

            // 2. DraftsOnly denied
            var draftsOnly = new AgentSettings { KmailEnabled = true, SendMode = AgentSendMode.DraftsOnly };
            var eDrafts = AgentPolicyService.EvaluateSendRequest(draftsOnly, acc, "a@b.com", null, null, null, 0, 0, null, now);
            Assert(eDrafts.Disposition == SendDisposition.Denied, "DraftsOnly must deny sending.");

            // 3. PromptOnSend -> RequiresDesktopApproval
            var promptSettings = new AgentSettings { KmailEnabled = true, SendMode = AgentSendMode.PromptOnSend };
            var ePrompt = AgentPolicyService.EvaluateSendRequest(promptSettings, acc, "a@b.com", null, null, null, 0, 0, null, now);
            Assert(ePrompt.Disposition == SendDisposition.RequiresDesktopApproval, "PromptOnSend must require approval.");

            // 4. Two-tier outbound attachments
            var attBlocked = AgentPolicyService.EvaluateSendRequest(promptSettings, acc, "a@b.com", null, null, new[] { inOutboxFile }, 0, 0, null, now);
            Assert(attBlocked.Disposition == SendDisposition.Denied, "Attachments must be denied when AllowOutboundAttachments=false.");

            var trusted = new AgentSettings
            {
                KmailEnabled = true,
                SendMode = AgentSendMode.TrustedAutoSend,
                TrustedRecipientAllowlist = new List<string> { "@good.com" },
                AllowOutboundAttachments = true,
                AllowedOutboundAttachmentFolders = new List<string> { outbox },
                MaxSendsPerHour = 2,
                MaxRecipientsPerEmail = 2
            };

            // Allowlisted + approved folder -> Silent Auto-Send
            var eAutoOk = AgentPolicyService.EvaluateSendRequest(trusted, acc, "alice@good.com", null, null, new[] { inOutboxFile }, 0, 0, null, now);
            Assert(eAutoOk.Disposition == SendDisposition.AllowSilentAutoSend && !eAutoOk.RequiresExternalAttachmentApproval,
                "Allowlisted recipient + approved folder attachment should auto-send.");

            // Allowlisted + prefix-trap sibling folder -> MUST force external approval!
            var ePrefixTrap = AgentPolicyService.EvaluateSendRequest(trusted, acc, "alice@good.com", null, null, new[] { evilPrefixFile }, 0, 0, null, now);
            Assert(ePrefixTrap.Disposition == SendDisposition.RequiresDesktopApproval && ePrefixTrap.RequiresExternalAttachmentApproval,
                "Sibling prefix folder AgentOutboxEvil must NOT match AgentOutbox.");

            // Allowlisted + outside folder -> MUST force external approval even in TrustedAutoSend!
            var eOutside = AgentPolicyService.EvaluateSendRequest(trusted, acc, "alice@good.com", null, null, new[] { outsideFile }, 0, 0, null, now);
            Assert(eOutside.Disposition == SendDisposition.RequiresDesktopApproval && eOutside.RequiresExternalAttachmentApproval,
                "Outside file must require explicit desktop approval even in TrustedAutoSend.");

            // Unknown recipient -> falls back to desktop approval unless AllowUnrestrictedAutoSend=true
            var eUnknown = AgentPolicyService.EvaluateSendRequest(trusted, acc, "stranger@other.com", null, null, null, 0, 0, null, now);
            Assert(eUnknown.Disposition == SendDisposition.RequiresDesktopApproval, "Unknown recipient must fall back to popup.");

            trusted.AllowUnrestrictedAutoSend = true;
            var eUnrestricted = AgentPolicyService.EvaluateSendRequest(trusted, acc, "stranger@other.com", null, null, null, 0, 0, null, now);
            Assert(eUnrestricted.Disposition == SendDisposition.AllowSilentAutoSend, "AllowUnrestrictedAutoSend should permit silent send without attachments.");

            // 5. Caps: rate limit, recipient limit, queue limit, emergency pause
            var eRate = AgentPolicyService.EvaluateSendRequest(trusted, acc, "alice@good.com", null, null, null, 2, 0, null, now);
            Assert(eRate.Disposition == SendDisposition.Denied, "Rate limit must deny when sentCountLastHour >= MaxSendsPerHour.");

            var eRecip = AgentPolicyService.EvaluateSendRequest(trusted, acc, "a@good.com, b@good.com, c@good.com", null, null, null, 0, 0, null, now);
            Assert(eRecip.Disposition == SendDisposition.Denied, "Recipient limit must deny when count > MaxRecipientsPerEmail.");

            var eQueue = AgentPolicyService.EvaluateSendRequest(promptSettings, acc, "a@b.com", null, null, null, 0, AgentPolicyService.MaxPendingApprovalQueue, null, now);
            Assert(eQueue.Disposition == SendDisposition.Denied, "Pending queue cap must deny.");

            var ePaused = AgentPolicyService.EvaluateSendRequest(trusted, acc, "alice@good.com", null, null, null, 0, 0, now.AddMinutes(10), now);
            Assert(ePaused.Disposition == SendDisposition.Denied, "Active pause must deny.");
        }

        private static async Task TestV2AgentSendFlowAsync(string root)
        {
            var config = new ConfigService();
            var acc = new EmailAccount { Id = "v2acc", Name = "Work", Email = "work@example.com", IsEnabled = true };
            config.SaveAccounts(new List<EmailAccount> { acc });

            var agentSettingsSvc = new AgentSettingsService(ConfigService.AgentPolicyFilePath);
            agentSettingsSvc.Save(new AgentSettings
            {
                KmailEnabled = true,
                SendMode = AgentSendMode.PromptOnSend
            });

            var db = new MailDatabaseService(ConfigService.MailDatabaseFilePath, new MailDbKeyVaultService(ConfigService.MailDbKeyFilePath));
            var imap = new ImapService();
            var draftSvc = new DraftService(db, imap, agentSettingsSvc);
            var agent = new KmailAgentService(config, db, imap, agentSettingsSvc, draftSvc);

            try
            {
                // 1. Locked workstation auto-rejects & saves agent draft
                WorkstationLockDetector.OverrideForTests = () => true;
                var lockedRes = await agent.SendEmailAsync("mcp", acc.Email, to: "bob@example.com", subject: "Locked Test", bodyMarkdown: "Locked body");
                Assert(!lockedRes.Success && lockedRes.PolicyDenied && lockedRes.Data != null &&
                       lockedRes.Data.Status == "rejected_locked" && !string.IsNullOrWhiteSpace(lockedRes.Data.SavedDraftId),
                    "Locked workstation must reject_locked and save an agent draft.");

                // 2. Unlocked PromptOnSend launches approval host & returns pending_approval when waitSeconds=0
                WorkstationLockDetector.OverrideForTests = () => false;
                bool launched = false;
                agent.LaunchApprovalHostOverride = reqId => { launched = true; return true; };

                var pendingRes = await agent.SendEmailAsync("cli", acc.Email, to: "bob@example.com", subject: "Async Test", bodyMarkdown: "Hello", waitSeconds: 0);
                Assert(launched, "Approval host launcher was not invoked.");
                Assert(pendingRes.Success && pendingRes.Data != null && pendingRes.Data.Status == "pending_approval",
                    "Expected pending_approval with waitSeconds=0.");

                string reqId = pendingRes.Data!.RequestId;
                var status1 = agent.GetSendStatus("mcp", reqId);
                Assert(status1.Success && status1.Data!.Status == "pending_approval", "GetSendStatus should report pending_approval.");

                // Simulate desktop approval completion
                db.UpdateSendRequestResolution(reqId, SendRequestStatus.Sent, "Sent OK");
                var status2 = agent.GetSendStatus("mcp", reqId);
                Assert(status2.Success && status2.Data!.Status == "sent", "GetSendStatus should report sent after resolution.");

                // 3. Reject All & Pause blocks subsequent sends until cleared
                var pendingRes2 = await agent.SendEmailAsync("mcp", acc.Email, to: "bob2@example.com", subject: "Queue Test", bodyMarkdown: "Hello 2", waitSeconds: 0);
                Assert(pendingRes2.Success && pendingRes2.Data != null && pendingRes2.Data.Status == "pending_approval", "Second pending request failed.");

                var rejectedIds = db.RejectAllPendingSendRequestsAndPause(TimeSpan.FromMinutes(15), "Paused by user");
                Assert(rejectedIds.Contains(pendingRes2.Data!.RequestId), "RejectAllAndPause did not reject queued request.");

                var blockedWhilePaused = await agent.SendEmailAsync("mcp", acc.Email, to: "bob3@example.com", subject: "Paused", bodyMarkdown: "Nope");
                Assert(!blockedWhilePaused.Success && blockedWhilePaused.PolicyDenied, "Send must be denied while paused.");
            }
            finally
            {
                WorkstationLockDetector.OverrideForTests = null;
            }
        }

        private static void TestKmailInstallerVerification(string root)
        {
            string sampleExe = Path.Combine(root, "kmail_sample.exe");
            byte[] payload = System.Text.Encoding.UTF8.GetBytes("kerkenz-cli-test-payload");
            File.WriteAllBytes(sampleExe, payload);
            string expectedHex = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();

            Assert(KmailInstallerService.ParseExpectedSha256($"{expectedHex}  kmail.exe") == expectedHex, "Standard two-space sha256 manifest failed.");
            Assert(KmailInstallerService.ParseExpectedSha256($"{expectedHex.ToUpperInvariant()} *kmail.exe") == expectedHex, "Binary-mode asterisk sha256 manifest failed.");
            Assert(KmailInstallerService.ParseExpectedSha256(expectedHex) == expectedHex, "Bare hex sha256 manifest failed.");
            Assert(KmailInstallerService.ParseExpectedSha256($"{expectedHex}  other.exe") == null, "Wrong filename must be rejected.");
            Assert(KmailInstallerService.ParseExpectedSha256("not-a-valid-hash  kmail.exe") == null, "Invalid hex must be rejected.");
            Assert(KmailInstallerService.ParseExpectedSha256("   ") == null, "Empty manifest must be rejected.");

            Assert(KmailInstallerService.VerifyFileSha256(sampleExe, expectedHex), "VerifyFileSha256 failed on valid file.");
            Assert(KmailInstallerService.VerifyFileSha256(sampleExe, expectedHex.ToUpperInvariant()), "VerifyFileSha256 should be case-insensitive.");

            byte[] tampered = (byte[])payload.Clone();
            tampered[0] ^= 0xFF;
            File.WriteAllBytes(sampleExe, tampered);
            Assert(!KmailInstallerService.VerifyFileSha256(sampleExe, expectedHex), "VerifyFileSha256 must fail on tampered file.");

            // Verify KmailInstallerService no longer exposes embedded extraction APIs
            Assert(typeof(KmailInstallerService).GetField("EmbeddedResourceName") == null, "EmbeddedResourceName must be removed.");
            Assert(typeof(KmailInstallerService).GetMethod("HasEmbeddedBinary") == null, "HasEmbeddedBinary must be removed.");

            // Verify compiled KerkenezMail.dll does not embed KerkenezMail.Embedded.kmail.exe
            string? repoRoot = FindRepoRoot(AppContext.BaseDirectory);
            if (repoRoot != null)
            {
                string dllPath = Path.Combine(repoRoot, "bin", "Debug", "net10.0-windows10.0.19041.0", "KerkenezMail.dll");
                if (File.Exists(dllPath))
                {
                    using var fs = File.OpenRead(dllPath);
                    using var pe = new PEReader(fs);
                    var mr = pe.GetMetadataReader();
                    foreach (var handle in mr.ManifestResources)
                    {
                        string resName = mr.GetString(mr.GetManifestResource(handle).Name);
                        Assert(!string.Equals(resName, "KerkenezMail.Embedded.kmail.exe", StringComparison.OrdinalIgnoreCase),
                            "KerkenezMail.dll must not embed KerkenezMail.Embedded.kmail.exe.");
                    }
                }
            }
        }

        private static string? FindRepoRoot(string startDir)
        {
            var dir = new DirectoryInfo(startDir);
            while (dir != null)
            {
                if (File.Exists(Path.Combine(dir.FullName, "KerkenezMail.csproj")))
                {
                    return dir.FullName;
                }
                dir = dir.Parent;
            }
            return null;
        }

        private static void TestReadStatusSyncAndSchemaV4(string root)
        {
            // 1. AppSettings ReadStatusSyncMode backward-compatible migration
            var legacySeen = new AppSettings { MarkAsSeen = true, ReadSyncMode = null };
            Assert(legacySeen.GetEffectiveReadSyncMode() == ReadStatusSyncMode.DuringFetch,
                "Legacy MarkAsSeen=true must map to DuringFetch.");

            var legacyUnseen = new AppSettings { MarkAsSeen = false, ReadSyncMode = null };
            Assert(legacyUnseen.GetEffectiveReadSyncMode() == ReadStatusSyncMode.Never,
                "Legacy MarkAsSeen=false must map to Never.");

            legacySeen.SetReadSyncMode(ReadStatusSyncMode.AfterReadInApp);
            Assert(legacySeen.GetEffectiveReadSyncMode() == ReadStatusSyncMode.AfterReadInApp && !legacySeen.MarkAsSeen,
                "SetReadSyncMode(AfterReadInApp) must clear MarkAsSeen.");

            // 2. Schema v3 -> v4 migration + key rotation preservation
            string subDir = Path.Combine(root, "db_v3");
            Directory.CreateDirectory(subDir);
            string dbPath = Path.Combine(subDir, "mailcache.db");
            string keyPath = Path.Combine(subDir, "dbkey.dat");

            using (var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString()))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = @"
CREATE TABLE db_meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
CREATE TABLE emails (
    id INTEGER PRIMARY KEY AUTOINCREMENT, account_id TEXT NOT NULL, folder INTEGER NOT NULL,
    uid INTEGER NOT NULL, uid_validity INTEGER NOT NULL DEFAULT 0, date_utc INTEGER NOT NULL,
    is_read INTEGER NOT NULL DEFAULT 0, is_archived INTEGER NOT NULL DEFAULT 0,
    is_mailing_list INTEGER NOT NULL DEFAULT 0, has_newsletter_footer INTEGER NOT NULL DEFAULT 0,
    priority INTEGER NULL, summary_state INTEGER NOT NULL DEFAULT 0, has_attachments INTEGER NOT NULL DEFAULT 0,
    has_full_body INTEGER NOT NULL DEFAULT 0, key_id INTEGER NOT NULL, envelope_enc BLOB NOT NULL,
    body_enc BLOB NULL, cached_utc INTEGER NOT NULL, notified_utc INTEGER NULL,
    UNIQUE(account_id, folder, uid)
);
CREATE TABLE folder_sync_state (
    account_id TEXT NOT NULL, folder INTEGER NOT NULL, uid_validity INTEGER NOT NULL DEFAULT 0,
    last_synced_utc INTEGER NOT NULL, unread_count INTEGER NOT NULL DEFAULT 0,
    PRIMARY KEY(account_id, folder)
);
CREATE TABLE drafts (
    id TEXT PRIMARY KEY, account_id TEXT NOT NULL, origin INTEGER NOT NULL DEFAULT 0,
    is_synced_server INTEGER NOT NULL DEFAULT 0, server_uid INTEGER NULL, server_uid_validity INTEGER NULL,
    created_utc INTEGER NOT NULL, updated_utc INTEGER NOT NULL, key_id INTEGER NOT NULL, payload_enc BLOB NOT NULL
);
CREATE TABLE agent_activity (
    id INTEGER PRIMARY KEY AUTOINCREMENT, timestamp_utc INTEGER NOT NULL, source TEXT NOT NULL,
    action TEXT NOT NULL, account_email TEXT NULL, outcome TEXT NOT NULL, summary TEXT NOT NULL
);
CREATE TABLE send_requests (
    id TEXT PRIMARY KEY, account_id TEXT NOT NULL, source TEXT NOT NULL, status INTEGER NOT NULL,
    requires_ext_att_approval INTEGER NOT NULL DEFAULT 0, recipient_count INTEGER NOT NULL DEFAULT 0,
    created_utc INTEGER NOT NULL, expires_utc INTEGER NOT NULL, resolved_utc INTEGER NULL,
    draft_id TEXT NULL, result_message TEXT NULL, key_id INTEGER NOT NULL, payload_enc BLOB NOT NULL
);
INSERT INTO db_meta(key, value) VALUES('schema_version', '3');
PRAGMA user_version = 3;";
                cmd.ExecuteNonQuery();
            }

            var vault = new MailDbKeyVaultService(keyPath);
            var db = new MailDatabaseService(dbPath, vault);
            var acc = new EmailAccount { Id = "acc_kt13", Name = "Work", Email = "work@example.com", IsEnabled = true };

            // Insert 2 unread Inbox emails and 1 unread Sent email
            db.UpsertEmail(new EmailItem
            {
                AccountId = acc.Id, AccountName = acc.Name, AccountEmail = acc.Email,
                Folder = MailFolderType.Inbox, UniqueId = 10, Subject = "Unread 1", Sender = "a@b.com",
                Date = DateTimeOffset.UtcNow, IsRead = false, CleanBody = "B1", DisplayBody = "B1", RawBody = "B1", IsBodyLoaded = true
            }, 30);
            db.UpsertEmail(new EmailItem
            {
                AccountId = acc.Id, AccountName = acc.Name, AccountEmail = acc.Email,
                Folder = MailFolderType.Inbox, UniqueId = 11, Subject = "Unread 2", Sender = "a@b.com",
                Date = DateTimeOffset.UtcNow, IsRead = false, CleanBody = "B2", DisplayBody = "B2", RawBody = "B2", IsBodyLoaded = true
            }, 30);
            db.UpsertEmail(new EmailItem
            {
                AccountId = acc.Id, AccountName = acc.Name, AccountEmail = acc.Email,
                Folder = MailFolderType.Sent, UniqueId = 99, Subject = "Sent 1", Sender = acc.Email,
                Date = DateTimeOffset.UtcNow, IsRead = false, CleanBody = "S1", DisplayBody = "S1", RawBody = "S1", IsBodyLoaded = true
            }, 30);

            // Seed folder_sync_state row
            db.SyncFolderFlagsAndDeletions(acc.Id, MailFolderType.Inbox, 1, null, new Dictionary<uint, bool>(), 2);
            Assert(db.GetTotalUnreadInboxCount(new[] { acc.Id }) == 2, "Expected 2 unread Inbox emails initially.");

            // Mark UID 10 read -> unread_count in folder_sync_state and GetTotalUnreadInboxCount must both become 1
            db.UpdateEmailReadStatus(acc.Id, MailFolderType.Inbox, new uint[] { 10 }, isRead: true);
            Assert(db.GetTotalUnreadInboxCount(new[] { acc.Id }) == 1, "Expected 1 unread Inbox email after marking UID 10 read.");

            using (var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString()))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT unread_count FROM folder_sync_state WHERE account_id = @acc AND folder = @folder;";
                cmd.Parameters.AddWithValue("@acc", acc.Id);
                cmd.Parameters.AddWithValue("@folder", (int)MailFolderType.Inbox);
                int syncedUnread = Convert.ToInt32(cmd.ExecuteScalar() ?? -1);
                Assert(syncedUnread == 1, $"Expected folder_sync_state.unread_count == 1, got {syncedUnread}.");
            }

            // Delete UID 11 -> unread_count and GetTotalUnreadInboxCount must both drop to 0
            db.DeleteEmails(acc.Id, MailFolderType.Inbox, new uint[] { 11 });
            Assert(db.GetTotalUnreadInboxCount(new[] { acc.Id }) == 0, "Expected 0 unread Inbox emails after deleting UID 11.");

            // pending_read_marks CRUD + maxAttempts pruning
            Assert(!db.HasPendingReadMarks(), "pending_read_marks should be empty initially.");
            db.EnqueuePendingReadMarks(acc.Id, MailFolderType.Inbox, new uint[] { 10, 11 }, isRead: true);
            Assert(db.HasPendingReadMarks(), "HasPendingReadMarks should be true after enqueue.");
            var queued = db.GetPendingReadMarks();
            Assert(queued.Count == 2 && queued.All(x => x.TargetIsRead && x.Attempts == 0), "GetPendingReadMarks mismatch.");

            db.RemovePendingReadMarks(acc.Id, MailFolderType.Inbox, new uint[] { 10 });
            queued = db.GetPendingReadMarks();
            Assert(queued.Count == 1 && queued[0].Uid == 11, "RemovePendingReadMarks failed.");

            db.IncrementPendingReadMarkAttempts(acc.Id, MailFolderType.Inbox, new uint[] { 11 }, maxAttempts: 2);
            queued = db.GetPendingReadMarks();
            Assert(queued.Count == 1 && queued[0].Attempts == 1, "First IncrementPendingReadMarkAttempts should keep row with attempts=1.");

            db.IncrementPendingReadMarkAttempts(acc.Id, MailFolderType.Inbox, new uint[] { 11 }, maxAttempts: 2);
            Assert(!db.HasPendingReadMarks(), "Second IncrementPendingReadMarkAttempts at maxAttempts=2 should prune row.");

            // Key rotation continues to work on Schema v4
            var (rotated, reencrypted) = db.RotateEncryptionKey(force: true, rotationDays: 30);
            Assert(rotated && reencrypted >= 2, $"Expected key rotation to re-encrypt remaining rows on Schema v4, got {reencrypted}.");
            Assert(vault.GetMetadataOnly().KeyCount == 1 && vault.GetMetadataOnly().ActiveKeyId == 2,
                "Old key should be retired after Schema v4 key rotation.");
        }

        private static void TestKerkenezEngineIntegration(string root)
        {
            // 1. New install defaults
            var def = AppSettings.CreateDefault();
            Assert(def.AiBackend == "KerkenezEngine", $"Expected default AiBackend=KerkenezEngine, got {def.AiBackend}.");
            Assert(def.IsKerkenezEngine, "Expected IsKerkenezEngine=true.");
            Assert(def.KerkenezEnginePort == 18787, $"Expected default port 18787, got {def.KerkenezEnginePort}.");
            Assert(def.KerkenezEngineDevice == "Gpu" && !def.IsKerkenezEngineCpuOnly, "Expected default device Gpu.");
            Assert(def.KerkenezEngineKeepInMemory, "Expected default KeepInMemory=true.");
            Assert(def.MaxSummaryEmailChars == 12000, $"Expected default MaxSummaryEmailChars=12000, got {def.MaxSummaryEmailChars}.");
            Assert(def.GetEffectiveEndpointUrl() == "http://127.0.0.1:18787/v1/chat/completions", "Endpoint URL mismatch for KerkenezEngine.");
            Assert(!def.SystemPrompt.Contains("4. Reasoning Models", StringComparison.OrdinalIgnoreCase), "Summary prompt should remove Reasoning Rule 4.");
            Assert(!def.AskMoreSystemPrompt.Contains("5. Reasoning Models", StringComparison.OrdinalIgnoreCase), "AskMore prompt should remove Reasoning Rule 5.");

            // 2. Existing user backends preserved; blank/invalid values healed
            foreach (var existing in new[] { "LlamaCpp", "Ollama", "Cloud", "None" })
            {
                string json = $"{{\"AiBackend\":\"{existing}\",\"MaxSummaryEmailChars\":4000,\"KerkenezEnginePort\":0,\"KerkenezEngineDevice\":\"cpu\"}}";
                var loaded = System.Text.Json.JsonSerializer.Deserialize<AppSettings>(json)!;
                var healed = ConfigService.HealAndNormalizeSettings(loaded);
                Assert(healed.AiBackend == existing, $"Existing backend '{existing}' must be preserved, got '{healed.AiBackend}'.");
                Assert(healed.MaxSummaryEmailChars == 4000, "Existing user MaxSummaryEmailChars override must be preserved.");
                Assert(healed.KerkenezEnginePort == 18787, "Invalid port <= 0 must heal to 18787.");
                Assert(healed.KerkenezEngineDevice == "Cpu", "Device 'cpu' must normalize to 'Cpu'.");
            }

            var blankBackend = ConfigService.HealAndNormalizeSettings(new AppSettings { AiBackend = "", KerkenezEngineDevice = "unknown", KerkenezEnginePort = -5 });
            Assert(blankBackend.AiBackend == "KerkenezEngine", "Blank AiBackend must default to KerkenezEngine.");
            Assert(blankBackend.KerkenezEngineDevice == "Gpu", "Invalid device must normalize to Gpu.");
            Assert(blankBackend.KerkenezEnginePort == 18787, "Negative port must heal to 18787.");

            // Custom user prompt preserved while untouched legacy default migrates
            var customPrompt = ConfigService.HealAndNormalizeSettings(new AppSettings
            {
                SystemPrompt = "My custom Priority prompt",
                AskMoreSystemPrompt = "My custom AskMore prompt"
            });
            Assert(customPrompt.SystemPrompt == "My custom Priority prompt", "Custom SystemPrompt should be preserved.");
            Assert(customPrompt.AskMoreSystemPrompt == "My custom AskMore prompt", "Custom AskMoreSystemPrompt should be preserved.");

            // 3. Version comparison & GitHub releases/latest parsing
            Assert(!SummarizationEngineInstallerService.IsNewerVersion("1.0.0", "v1.0.0"), "v1.0.0 should not be newer than 1.0.0.");
            Assert(SummarizationEngineInstallerService.IsNewerVersion("1.0.0", "v1.0.1"), "v1.0.1 must be newer than 1.0.0.");
            Assert(SummarizationEngineInstallerService.IsNewerVersion("1.0.0", "v1.2.0"), "v1.2.0 must be newer than 1.0.0.");
            Assert(!SummarizationEngineInstallerService.IsNewerVersion("1.2.0", "v1.1.9"), "v1.1.9 must not be newer than 1.2.0.");

            string sampleReleaseJson = @"{
              ""tag_name"": ""v1.1.0"",
              ""assets"": [
                { ""name"": ""kerkenez-summarization-engine-win-x64.zip"", ""browser_download_url"": ""https://github.com/KerkenezDev/summarization-engine/releases/download/v1.1.0/kerkenez-summarization-engine-win-x64.zip"" },
                { ""name"": ""kerkenez-summarization-engine-win-x64.zip.sha256"", ""browser_download_url"": ""https://github.com/KerkenezDev/summarization-engine/releases/download/v1.1.0/kerkenez-summarization-engine-win-x64.zip.sha256"" }
              ]
            }";
            var fakeInstalled10 = new SummarizationEngineStatus { IsInstalled = true, IsBundleValid = true, InstalledVersion = "1.0.0" };
            var checkUpdate = SummarizationEngineInstallerService.ParseLatestReleaseResponse(sampleReleaseJson, fakeInstalled10);
            Assert(checkUpdate.Success && checkUpdate.UpdateAvailable && checkUpdate.LatestVersion == "1.1.0", "Expected update available 1.0.0 -> 1.1.0.");
            Assert(checkUpdate.ZipDownloadUrl!.EndsWith("kerkenez-summarization-engine-win-x64.zip"), "Zip asset URL not extracted.");

            var fakeInstalled11 = new SummarizationEngineStatus { IsInstalled = true, IsBundleValid = true, InstalledVersion = "1.1.0" };
            var checkUpToDate = SummarizationEngineInstallerService.ParseLatestReleaseResponse(sampleReleaseJson, fakeInstalled11);
            Assert(checkUpToDate.Success && !checkUpToDate.UpdateAvailable, "Expected up-to-date when installed == latest.");

            // 4. Synthetic verified bundle zip install, bundle.json sampling read & atomic update swap
            string engineParent = Path.Combine(root, "engine_test");
            string targetDir = Path.Combine(engineParent, "SummarizationEngine");
            Directory.CreateDirectory(engineParent);

            string CreateSyntheticBundleZip(string version)
            {
                string zipPath = Path.Combine(engineParent, $"bundle_{version}.zip");
                using var archive = ZipFile.Open(zipPath, ZipArchiveMode.Create);
                using (var w = new StreamWriter(archive.CreateEntry("bundle.json").Open()))
                {
                    w.Write($@"{{
                      ""schema_version"": 1,
                      ""engine_version"": ""{version}"",
                      ""binary"": ""llama-server.exe"",
                      ""model"": ""model.gguf"",
                      ""model_id"": ""kerkenez-sum-qwen3-1.7b"",
                      ""quant"": ""IQ4_XS"",
                      ""default_host"": ""127.0.0.1"",
                      ""default_port"": 18787,
                      ""default_args"": [""-m"", ""{{model}}"", ""--port"", ""{{port}}"", ""-ngl"", ""99""],
                      ""cpu_fallback_args"": [""-m"", ""{{model}}"", ""--port"", ""{{port}}"", ""-ngl"", ""0""],
                      ""recommended_sampling"": {{
                        ""mail_summary"": {{ ""temperature"": 0.2, ""max_tokens"": 256 }},
                        ""ask_more"": {{ ""temperature"": 0.0, ""max_tokens"": 1024 }}
                      }}
                    }}");
                }
                using (var w = new StreamWriter(archive.CreateEntry("llama-server.exe").Open())) w.Write("stub-exe-" + version);
                using (var w = new StreamWriter(archive.CreateEntry("model.gguf").Open())) w.Write("stub-gguf-" + version);
                return zipPath;
            }

            string zip10 = CreateSyntheticBundleZip("1.0.0");
            bool stopCalled = false;
            var res10 = SummarizationEngineInstallerService.InstallFromVerifiedArchive(
                zip10,
                targetDir,
                Path.Combine(engineParent, "staging10"),
                Path.Combine(engineParent, "backup10"),
                stopOwnedEngine: () => stopCalled = true);
            Assert(res10.Success && res10.InstalledVersion == "1.0.0" && stopCalled, $"Fresh bundle install failed: {res10.Message}");

            var st10 = SummarizationEngineInstallerService.GetStatus(targetDir);
            Assert(st10.IsInstalled && st10.IsBundleValid && st10.InstalledVersion == "1.0.0", "Installed status mismatch for v1.0.0.");

            var (sumTemp, sumTok) = SummarizationEngineInstallerService.GetRecommendedSampling("mail_summary", 0.5, 500, targetDir);
            Assert(Math.Abs(sumTemp - 0.2) < 1e-6 && sumTok == 256, $"Unexpected mail_summary sampling: {sumTemp}, {sumTok}");

            var (askTemp, askTok) = SummarizationEngineInstallerService.GetRecommendedSampling("ask_more", 0.5, 500, targetDir);
            Assert(Math.Abs(askTemp - 0.0) < 1e-6 && askTok == 1024, $"Unexpected ask_more sampling: {askTemp}, {askTok}");

            // Atomic update swap v1.0.0 -> v1.1.0
            string zip11 = CreateSyntheticBundleZip("1.1.0");
            var res11 = SummarizationEngineInstallerService.InstallFromVerifiedArchive(
                zip11,
                targetDir,
                Path.Combine(engineParent, "staging11"),
                Path.Combine(engineParent, "backup11"));
            Assert(res11.Success && res11.InstalledVersion == "1.1.0", $"Atomic update swap failed: {res11.Message}");
            Assert(SummarizationEngineInstallerService.GetStatus(targetDir).InstalledVersion == "1.1.0", "Version did not update to 1.1.0.");

            // Zip slip traversal entry must be rejected
            string evilZip = Path.Combine(engineParent, "evil.zip");
            using (var archive = ZipFile.Open(evilZip, ZipArchiveMode.Create))
            {
                using var w = new StreamWriter(archive.CreateEntry("../escape.txt").Open());
                w.Write("evil");
            }
            var evilRes = SummarizationEngineInstallerService.InstallFromVerifiedArchive(
                evilZip,
                Path.Combine(engineParent, "EvilTarget"),
                Path.Combine(engineParent, "stagingEvil"),
                Path.Combine(engineParent, "backupEvil"));
            Assert(!evilRes.Success, "Zip traversal archive must be rejected.");
        }
    }
}
