using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using KerkenezMail.Models;
using KerkenezMail.Services;

namespace KerkenezMail.Cli
{
    internal sealed class CliCommandHandler
    {
        private static readonly JsonSerializerOptions PrettyJson = new JsonSerializerOptions
        {
            WriteIndented = true
        };

        private readonly KmailAgentService _agent;

        public CliCommandHandler(KmailAgentService agent)
        {
            _agent = agent ?? throw new ArgumentNullException(nameof(agent));
        }

        public static void PrintHelp()
        {
            Console.WriteLine($@"kmail {ConfigService.GetCurrentVersion()} — Kerkenez Mail CLI & Local MCP Server

Usage:
  kmail --version
  kmail mcp                                      Start stdio MCP server
  kmail status [--json]                          Show kmail policy & database status
  kmail accounts [--json]                        List configured accounts & permissions
  kmail list [options]                           List emails (inbox/sent/archive/spam/trash)
  kmail search <query> [options]                 Search local cache (or --server)
  kmail read <account> <uid> [options]           Read full email body & metadata
  kmail sync [--account <id|email>] [--folder f] Sync folder(s) from IMAP into cache
  kmail attachments list <account> <uid> [--folder f] [--json]
  kmail attachments download <account> <uid> (--part <idx> | --name <file>) [--folder f] [--json]
  kmail triage <action> <account> <uid...> [--folder f] [--json]
      actions: mark-read, mark-unread, archive, move-to-inbox, move-to-trash
  kmail draft list [--account <id|email>] [--include-server] [--json]
  kmail draft get <draft_id> [--json]
  kmail draft create --account <id|email> [--to ...] [--cc ...] [--bcc ...]
                     [--subject ...] [--body ... | --body-file <path>]
                     [--reply-to-uid <uid>] [--reply-folder f] [--plaintext] [--json]
  kmail draft update <draft_id> [--to ...] [--cc ...] [--bcc ...] [--subject ...] [--body ...] [--json]
  kmail draft delete <draft_id> [--json]
  kmail send --account <id|email> [--to ...] [--cc ...] [--bcc ...] [--subject ...]
             [--body ... | --body-file <path>] [--draft-id <id>]
             [--reply-to-uid <uid>] [--reply-folder f] [--attach <path> ...]
             [--plaintext] [--wait <0-45>] [--json]
  kmail send-status <request_id> [--json]");
        }

        public async Task<int> ExecuteAsync(string[] args)
        {
            bool asJson = args.Any(a => a.Equals("--json", StringComparison.OrdinalIgnoreCase));
            string cmd = args[0].ToLowerInvariant();
            string[] rest = args.Skip(1).ToArray();

            try
            {
                return cmd switch
                {
                    "status" => HandleStatus(asJson),
                    "accounts" => HandleAccounts(asJson),
                    "list" => await HandleListAsync(rest, asJson),
                    "search" => await HandleSearchAsync(rest, asJson),
                    "read" => await HandleReadAsync(rest, asJson),
                    "sync" => await HandleSyncAsync(rest, asJson),
                    "attachments" => await HandleAttachmentsAsync(rest, asJson),
                    "triage" => await HandleTriageAsync(rest, asJson),
                    "draft" => await HandleDraftAsync(rest, asJson),
                    "send" => await HandleSendAsync(rest, asJson),
                    "send-status" => HandleSendStatus(rest, asJson),
                    _ => UsageError($"Unknown command '{args[0]}'. Run 'kmail --help'.")
                };
            }
            catch (Exception ex)
            {
                return OutputError(ex.Message, policyDenied: false, asJson);
            }
        }

        private int HandleStatus(bool asJson)
        {
            var res = _agent.GetStatus("cli");
            if (asJson)
            {
                Console.WriteLine(JsonSerializer.Serialize(res.Data, PrettyJson));
                return 0;
            }

            var s = res.Data!;
            Console.WriteLine($"kmail v{s.Version}");
            Console.WriteLine($"  Enabled:             {s.KmailEnabled}");
            Console.WriteLine($"  Send Mode (Active):  {s.EffectiveSendMode} (Configured: {s.ConfiguredSendMode})");
            Console.WriteLine($"  Sends (Last Hour):   {s.SendsInLastHour} / {s.MaxSendsPerHour} (Pending approvals: {s.PendingApprovalCount})");
            if (s.SendPausedUntilUtc.HasValue)
            {
                Console.WriteLine($"  Sending Paused Until:{s.SendPausedUntilUtc.Value.LocalDateTime:yyyy-MM-dd HH:mm:ss}");
            }
            Console.WriteLine($"  Incoming Attachments:{(s.AllowSafeIncomingAttachmentDownloads ? $" Safe allowlist up to {s.MaxIncomingAttachmentSizeMb} MB" : " Metadata only")}");
            Console.WriteLine($"  Sync Drafts to IMAP: {s.SyncDraftsToImap}");
            Console.WriteLine($"  Accounts Accessible: {s.AccessibleAccountCount} / {s.TotalAccountCount}");
            Console.WriteLine($"  Database:            {s.DatabasePath}");
            return 0;
        }

        private int HandleAccounts(bool asJson)
        {
            var res = _agent.ListAccounts("cli");
            if (!res.Success) return OutputError(res.Message, res.PolicyDenied, asJson);

            if (asJson)
            {
                Console.WriteLine(JsonSerializer.Serialize(res.Data, PrettyJson));
                return 0;
            }

            foreach (var acc in res.Data!)
            {
                Console.WriteLine($"{acc.Email} ({acc.Name}) [id={acc.Id}] enabled={acc.IsEnabled} readDraft={acc.AllowReadAndDraft} sendV2={acc.AllowSend}");
            }
            return 0;
        }

        private async Task<int> HandleListAsync(string[] args, bool asJson)
        {
            var opts = ParseOptions(args, out _);
            var folder = ParseFolder(GetOpt(opts, "folder"), MailFolderType.Inbox);
            string? account = GetOpt(opts, "account");
            bool unread = HasFlag(opts, "unread");
            bool sync = HasFlag(opts, "sync");
            int limit = ParseInt(GetOpt(opts, "limit"), 25);

            var res = await _agent.ListEmailsAsync("cli", folder, account, unread, limit, sync);
            if (!res.Success) return OutputError(res.Message, res.PolicyDenied, asJson);

            if (asJson)
            {
                Console.WriteLine(JsonSerializer.Serialize(res.Data, PrettyJson));
                return 0;
            }

            if (res.Data!.Count == 0)
            {
                Console.WriteLine($"No emails found in {folder}.");
                return 0;
            }

            foreach (var e in res.Data)
            {
                string readFlag = e.IsRead ? " " : "*";
                string att = e.HasAttachments ? $" [att:{e.AttachmentCount}]" : "";
                Console.WriteLine($"{readFlag} [{e.Uid}] {e.Date.LocalDateTime:yyyy-MM-dd HH:mm} | {e.AccountEmail} | {e.Sender} | {e.Subject}{att}");
            }
            return 0;
        }

        private async Task<int> HandleSearchAsync(string[] args, bool asJson)
        {
            var opts = ParseOptions(args, out var positionals);
            string? query = positionals.FirstOrDefault() ?? GetOpt(opts, "query");
            string? folderStr = GetOpt(opts, "folder");
            MailFolderType? folder = string.IsNullOrWhiteSpace(folderStr) ? null : ParseFolder(folderStr, MailFolderType.Inbox);
            string? account = GetOpt(opts, "account");
            string? sender = GetOpt(opts, "sender");
            string? subject = GetOpt(opts, "subject");
            bool unread = HasFlag(opts, "unread");
            bool server = HasFlag(opts, "server");
            int limit = ParseInt(GetOpt(opts, "limit"), 25);
            DateTimeOffset? since = ParseDate(GetOpt(opts, "since"));
            DateTimeOffset? before = ParseDate(GetOpt(opts, "before"));

            var res = await _agent.SearchEmailsAsync("cli", query, account, folder, sender, subject, since, before, unread, server, limit);
            if (!res.Success) return OutputError(res.Message, res.PolicyDenied, asJson);

            if (asJson)
            {
                Console.WriteLine(JsonSerializer.Serialize(res.Data, PrettyJson));
                return 0;
            }

            foreach (var e in res.Data!)
            {
                Console.WriteLine($"[{e.Folder}:{e.Uid}] {e.Date.LocalDateTime:yyyy-MM-dd HH:mm} | {e.AccountEmail} | {e.Sender} | {e.Subject}");
            }
            return 0;
        }

        private async Task<int> HandleReadAsync(string[] args, bool asJson)
        {
            var opts = ParseOptions(args, out var positionals);
            if (positionals.Count < 2 || !uint.TryParse(positionals[1], out uint uid))
            {
                return UsageError("Usage: kmail read <account_id_or_email> <uid> [--folder inbox] [--no-fetch] [--json]");
            }

            var folder = ParseFolder(GetOpt(opts, "folder"), MailFolderType.Inbox);
            bool fetchMissing = !HasFlag(opts, "no-fetch");

            var res = await _agent.GetEmailAsync("cli", positionals[0], uid, folder, fetchMissing);
            if (!res.Success) return OutputError(res.Message, res.PolicyDenied, asJson);

            if (asJson)
            {
                Console.WriteLine(JsonSerializer.Serialize(res.Data, PrettyJson));
                return 0;
            }

            var d = res.Data!;
            Console.WriteLine($"Subject: {d.Subject}");
            Console.WriteLine($"From:    {d.Sender}");
            Console.WriteLine($"Account: {d.AccountEmail} ({d.Folder} UID {d.Uid}, source={d.Source})");
            Console.WriteLine($"Date:    {d.Date.LocalDateTime:yyyy-MM-dd HH:mm:ss}");
            if (!string.IsNullOrWhiteSpace(d.Summary))
            {
                Console.WriteLine($"Summary: {d.Summary}");
            }
            if (d.Attachments.Count > 0)
            {
                Console.WriteLine("Attachments:");
                foreach (var a in d.Attachments)
                {
                    Console.WriteLine($"  [{a.PartIndex}] {a.FileName} ({a.FormattedSize}, {a.MimeType})");
                }
            }
            Console.WriteLine(new string('-', 60));
            Console.WriteLine(d.BodyText);
            return 0;
        }

        private async Task<int> HandleSyncAsync(string[] args, bool asJson)
        {
            var opts = ParseOptions(args, out _);
            var folder = ParseFolder(GetOpt(opts, "folder"), MailFolderType.Inbox);
            string? account = GetOpt(opts, "account");

            var res = await _agent.SyncFolderAsync("cli", folder, account);
            if (!res.Success) return OutputError(res.Message, res.PolicyDenied, asJson);

            if (asJson)
            {
                Console.WriteLine(JsonSerializer.Serialize(new { syncedCount = res.Data, message = res.Message }, PrettyJson));
            }
            else
            {
                Console.WriteLine(res.Message);
            }
            return 0;
        }

        private async Task<int> HandleAttachmentsAsync(string[] args, bool asJson)
        {
            if (args.Length < 1) return UsageError("Usage: kmail attachments <list|download> ...");
            string sub = args[0].ToLowerInvariant();
            var opts = ParseOptions(args.Skip(1).ToArray(), out var positionals);
            if (positionals.Count < 2 || !uint.TryParse(positionals[1], out uint uid))
            {
                return UsageError("Usage: kmail attachments <list|download> <account> <uid> [--folder inbox]");
            }

            var folder = ParseFolder(GetOpt(opts, "folder"), MailFolderType.Inbox);

            if (sub == "list")
            {
                var res = await _agent.ListAttachmentsAsync("cli", positionals[0], uid, folder);
                if (!res.Success) return OutputError(res.Message, res.PolicyDenied, asJson);

                if (asJson)
                {
                    Console.WriteLine(JsonSerializer.Serialize(res.Data, PrettyJson));
                }
                else
                {
                    foreach (var a in res.Data!)
                    {
                        Console.WriteLine($"[{a.PartIndex}] {a.FileName} ({a.FormattedSize}, {a.MimeType})");
                    }
                }
                return 0;
            }

            if (sub == "download")
            {
                string? partStr = GetOpt(opts, "part");
                int? partIdx = int.TryParse(partStr, out int p) ? p : null;
                string? name = GetOpt(opts, "name");
                if (!partIdx.HasValue && string.IsNullOrWhiteSpace(name))
                {
                    return UsageError("Specify --part <index> or --name <filename>.");
                }

                var res = await _agent.DownloadSafeAttachmentAsync("cli", positionals[0], uid, folder, partIdx, name);
                if (!res.Success) return OutputError(res.Message, res.PolicyDenied, asJson);

                if (asJson)
                {
                    Console.WriteLine(JsonSerializer.Serialize(new { path = res.Data, message = res.Message }, PrettyJson));
                }
                else
                {
                    Console.WriteLine(res.Message);
                }
                return 0;
            }

            return UsageError($"Unknown attachments subcommand '{sub}'.");
        }

        private async Task<int> HandleTriageAsync(string[] args, bool asJson)
        {
            var opts = ParseOptions(args, out var positionals);
            if (positionals.Count < 3)
            {
                return UsageError("Usage: kmail triage <mark-read|mark-unread|archive|move-to-inbox|move-to-trash> <account> <uid...> [--folder inbox]");
            }

            string action = positionals[0];
            string account = positionals[1];
            var uids = new List<uint>();
            foreach (var raw in positionals.Skip(2))
            {
                if (uint.TryParse(raw, out uint u) && u > 0) uids.Add(u);
            }

            var folder = ParseFolder(GetOpt(opts, "folder"), MailFolderType.Inbox);
            var res = await _agent.TriageEmailsAsync("cli", action, account, uids, folder);
            if (!res.Success) return OutputError(res.Message, res.PolicyDenied, asJson);

            if (asJson)
            {
                Console.WriteLine(JsonSerializer.Serialize(new { success = true, message = res.Message }, PrettyJson));
            }
            else
            {
                Console.WriteLine(res.Message);
            }
            return 0;
        }

        private async Task<int> HandleDraftAsync(string[] args, bool asJson)
        {
            if (args.Length < 1) return UsageError("Usage: kmail draft <list|get|create|update|delete> ...");
            string sub = args[0].ToLowerInvariant();
            var opts = ParseOptions(args.Skip(1).ToArray(), out var positionals);

            switch (sub)
            {
                case "list":
                {
                    string? account = GetOpt(opts, "account");
                    bool includeServer = HasFlag(opts, "include-server");
                    var res = await _agent.ListDraftsAsync("cli", account, includeServer);
                    if (!res.Success) return OutputError(res.Message, res.PolicyDenied, asJson);

                    if (asJson)
                    {
                        Console.WriteLine(JsonSerializer.Serialize(res.Data, PrettyJson));
                    }
                    else
                    {
                        foreach (var d in res.Data!)
                        {
                            Console.WriteLine($"[{d.Id}] ({d.Origin}) {d.AccountEmail} -> {d.To} | {d.Subject}");
                        }
                    }
                    return 0;
                }

                case "get":
                {
                    if (positionals.Count < 1) return UsageError("Usage: kmail draft get <draft_id>");
                    var res = _agent.GetDraft("cli", positionals[0]);
                    if (!res.Success) return OutputError(res.Message, res.PolicyDenied, asJson);

                    if (asJson)
                    {
                        Console.WriteLine(JsonSerializer.Serialize(res.Data, PrettyJson));
                    }
                    else
                    {
                        var d = res.Data!;
                        Console.WriteLine($"ID:      {d.Id}");
                        Console.WriteLine($"Origin:  {d.Origin} ({d.CreatedBy})");
                        Console.WriteLine($"From:    {d.AccountEmail}");
                        Console.WriteLine($"To:      {d.To}");
                        if (!string.IsNullOrWhiteSpace(d.Cc)) Console.WriteLine($"Cc:      {d.Cc}");
                        if (!string.IsNullOrWhiteSpace(d.Bcc)) Console.WriteLine($"Bcc:     {d.Bcc}");
                        Console.WriteLine($"Subject: {d.Subject}");
                        Console.WriteLine(new string('-', 60));
                        Console.WriteLine(d.BodyMarkdown);
                    }
                    return 0;
                }

                case "create":
                {
                    string? account = GetOpt(opts, "account");
                    if (string.IsNullOrWhiteSpace(account)) return UsageError("--account is required.");

                    string? body = GetOpt(opts, "body");
                    string? bodyFile = GetOpt(opts, "body-file");
                    if (body == null && !string.IsNullOrWhiteSpace(bodyFile))
                    {
                        body = await File.ReadAllTextAsync(bodyFile);
                    }

                    uint? replyToUid = uint.TryParse(GetOpt(opts, "reply-to-uid"), out uint rUid) ? rUid : null;
                    var replyFolder = ParseFolder(GetOpt(opts, "reply-folder"), MailFolderType.Inbox);
                    bool plaintext = HasFlag(opts, "plaintext");

                    var res = await _agent.CreateDraftAsync(
                        "cli", account, GetOpt(opts, "to"), GetOpt(opts, "cc"), GetOpt(opts, "bcc"),
                        GetOpt(opts, "subject"), body, replyToUid, replyFolder, plaintext);
                    if (!res.Success) return OutputError(res.Message, res.PolicyDenied, asJson);

                    if (asJson)
                    {
                        Console.WriteLine(JsonSerializer.Serialize(res.Data, PrettyJson));
                    }
                    else
                    {
                        Console.WriteLine($"Created draft {res.Data!.Id}: {res.Message}");
                    }
                    return 0;
                }

                case "update":
                {
                    if (positionals.Count < 1) return UsageError("Usage: kmail draft update <draft_id> [--to ...] [--subject ...] [--body ...]");
                    string? body = GetOpt(opts, "body");
                    string? bodyFile = GetOpt(opts, "body-file");
                    if (body == null && !string.IsNullOrWhiteSpace(bodyFile))
                    {
                        body = await File.ReadAllTextAsync(bodyFile);
                    }

                    var res = await _agent.UpdateDraftAsync(
                        "cli", positionals[0], GetOpt(opts, "to"), GetOpt(opts, "cc"), GetOpt(opts, "bcc"),
                        GetOpt(opts, "subject"), body, null);
                    if (!res.Success) return OutputError(res.Message, res.PolicyDenied, asJson);

                    if (asJson)
                    {
                        Console.WriteLine(JsonSerializer.Serialize(res.Data, PrettyJson));
                    }
                    else
                    {
                        Console.WriteLine($"Updated draft {res.Data!.Id}: {res.Message}");
                    }
                    return 0;
                }

                case "delete":
                {
                    if (positionals.Count < 1) return UsageError("Usage: kmail draft delete <draft_id>");
                    var res = await _agent.DeleteDraftAsync("cli", positionals[0]);
                    if (!res.Success) return OutputError(res.Message, res.PolicyDenied, asJson);

                    if (asJson)
                    {
                        Console.WriteLine(JsonSerializer.Serialize(new { deleted = true, id = res.Data }, PrettyJson));
                    }
                    else
                    {
                        Console.WriteLine($"Deleted draft {res.Data}.");
                    }
                    return 0;
                }

                default:
                    return UsageError($"Unknown draft subcommand '{sub}'.");
            }
        }

        private async Task<int> HandleSendAsync(string[] args, bool asJson)
        {
            var opts = ParseOptions(args, out _, out var multiOpts);
            string? account = GetOpt(opts, "account");
            string? draftId = GetOpt(opts, "draft-id");

            if (string.IsNullOrWhiteSpace(account) && string.IsNullOrWhiteSpace(draftId))
            {
                return UsageError("Usage: kmail send --account <id|email> --to <recipients> [--subject ...] [--body ... | --body-file <path>] [--draft-id <id>] [--attach <path> ...]");
            }

            string? body = GetOpt(opts, "body");
            string? bodyFile = GetOpt(opts, "body-file");
            if (body == null && !string.IsNullOrWhiteSpace(bodyFile))
            {
                body = await File.ReadAllTextAsync(bodyFile);
            }

            uint? replyToUid = uint.TryParse(GetOpt(opts, "reply-to-uid"), out uint rUid) ? rUid : null;
            var replyFolder = ParseFolder(GetOpt(opts, "reply-folder"), MailFolderType.Inbox);
            bool? plaintext = HasFlag(opts, "plaintext") ? true : null;
            int waitSeconds = ParseInt(GetOpt(opts, "wait"), 30);
            multiOpts.TryGetValue("attach", out var attachments);

            var res = await _agent.SendEmailAsync(
                "cli",
                account ?? string.Empty,
                GetOpt(opts, "to"),
                GetOpt(opts, "cc"),
                GetOpt(opts, "bcc"),
                GetOpt(opts, "subject"),
                body,
                replyToUid,
                replyFolder,
                draftId,
                attachments,
                plaintext,
                waitSeconds);

            if (!res.Success)
            {
                if (asJson && res.Data != null)
                {
                    Console.WriteLine(JsonSerializer.Serialize(new { error = res.Message, policyDenied = res.PolicyDenied, data = res.Data }, PrettyJson));
                    return res.PolicyDenied ? 2 : 1;
                }
                return OutputError(res.Message, res.PolicyDenied, asJson);
            }

            if (asJson)
            {
                Console.WriteLine(JsonSerializer.Serialize(res.Data, PrettyJson));
            }
            else
            {
                var d = res.Data!;
                Console.WriteLine($"[{d.Status}] request_id={d.RequestId}: {d.Message}");
                if (!string.IsNullOrWhiteSpace(d.SavedDraftId))
                {
                    Console.WriteLine($"  saved_draft_id={d.SavedDraftId}");
                }
            }
            return 0;
        }

        private int HandleSendStatus(string[] args, bool asJson)
        {
            ParseOptions(args, out var positionals);
            if (positionals.Count < 1)
            {
                return UsageError("Usage: kmail send-status <request_id> [--json]");
            }

            var res = _agent.GetSendStatus("cli", positionals[0]);
            if (!res.Success) return OutputError(res.Message, res.PolicyDenied, asJson);

            if (asJson)
            {
                Console.WriteLine(JsonSerializer.Serialize(res.Data, PrettyJson));
            }
            else
            {
                var d = res.Data!;
                Console.WriteLine($"[{d.Status}] request_id={d.RequestId}: {d.Message}");
                if (!string.IsNullOrWhiteSpace(d.SavedDraftId))
                {
                    Console.WriteLine($"  saved_draft_id={d.SavedDraftId}");
                }
            }
            return 0;
        }

        private static Dictionary<string, string?> ParseOptions(string[] args, out List<string> positionals) =>
            ParseOptions(args, out positionals, out _);

        private static Dictionary<string, string?> ParseOptions(
            string[] args,
            out List<string> positionals,
            out Dictionary<string, List<string>> multiOpts)
        {
            var dict = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            multiOpts = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            positionals = new List<string>();

            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                if (a.StartsWith("--", StringComparison.Ordinal))
                {
                    string key = a.Substring(2);
                    string val;
                    int eq = key.IndexOf('=');
                    if (eq > 0)
                    {
                        val = key.Substring(eq + 1);
                        key = key.Substring(0, eq);
                    }
                    else if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                    {
                        val = args[++i];
                    }
                    else
                    {
                        val = "true";
                    }

                    dict[key] = val;
                    if (!string.Equals(val, "true", StringComparison.Ordinal))
                    {
                        if (!multiOpts.TryGetValue(key, out var list))
                        {
                            list = new List<string>();
                            multiOpts[key] = list;
                        }
                        list.Add(val);
                    }
                }
                else
                {
                    positionals.Add(a);
                }
            }
            return dict;
        }

        private static string? GetOpt(Dictionary<string, string?> opts, string key) =>
            opts.TryGetValue(key, out var val) && !string.Equals(val, "true", StringComparison.Ordinal) ? val : null;

        private static bool HasFlag(Dictionary<string, string?> opts, string key) =>
            opts.ContainsKey(key);

        private static int ParseInt(string? val, int fallback) =>
            int.TryParse(val, out int parsed) ? parsed : fallback;

        private static DateTimeOffset? ParseDate(string? val)
        {
            if (string.IsNullOrWhiteSpace(val)) return null;
            if (DateTimeOffset.TryParse(val, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dt))
            {
                return dt;
            }
            return null;
        }

        internal static MailFolderType ParseFolder(string? val, MailFolderType fallback)
        {
            if (string.IsNullOrWhiteSpace(val)) return fallback;
            return val.Trim().ToLowerInvariant() switch
            {
                "inbox" => MailFolderType.Inbox,
                "sent" => MailFolderType.Sent,
                "archive" or "archived" => MailFolderType.Archive,
                "spam" or "junk" => MailFolderType.Spam,
                "trash" or "deleted" => MailFolderType.Trash,
                _ => Enum.TryParse<MailFolderType>(val, true, out var parsed) ? parsed : fallback
            };
        }

        private static int UsageError(string message)
        {
            Console.Error.WriteLine(message);
            return 1;
        }

        private static int OutputError(string message, bool policyDenied, bool asJson)
        {
            if (asJson)
            {
                Console.WriteLine(JsonSerializer.Serialize(new { error = message, policyDenied }, PrettyJson));
            }
            else
            {
                Console.Error.WriteLine(policyDenied ? $"[POLICY DENIED] {message}" : $"[ERROR] {message}");
            }
            return policyDenied ? 2 : 1;
        }
    }
}
