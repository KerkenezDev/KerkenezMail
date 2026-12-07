using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace KerkenezMail.Models
{
    public enum AgentSendMode
    {
        DraftsOnly = 0,
        PromptOnSend = 1,
        TrustedAutoSend = 2
    }

    public sealed class AgentAccountPermission
    {
        public bool AllowReadAndDraft { get; set; } = true;
        public bool AllowSend { get; set; } = true;
    }

    public sealed class AgentSettings
    {
        public bool KmailEnabled { get; set; } = false;
        public string InstalledKmailVersion { get; set; } = string.Empty;
        public AgentSendMode SendMode { get; set; } = AgentSendMode.DraftsOnly;

        public Dictionary<string, AgentAccountPermission> AccountPermissions { get; set; } =
            new Dictionary<string, AgentAccountPermission>(StringComparer.OrdinalIgnoreCase);

        // Milestone 1 options
        public bool AllowSafeIncomingAttachmentDownloads { get; set; } = false;
        public int MaxIncomingAttachmentSizeMb { get; set; } = 10;
        public bool SyncDraftsToImap { get; set; } = false;

        // Milestone 2 (V2) pre-wired policy options
        public List<string> TrustedRecipientAllowlist { get; set; } = new List<string>();
        public bool AllowUnrestrictedAutoSend { get; set; } = false;
        public bool AllowOutboundAttachments { get; set; } = false;
        public List<string> AllowedOutboundAttachmentFolders { get; set; } = new List<string>();
        public int MaxSendsPerHour { get; set; } = 10;
        public int MaxRecipientsPerEmail { get; set; } = 5;

        public AgentAccountPermission GetAccountPermission(string? accountId)
        {
            if (!string.IsNullOrWhiteSpace(accountId) && AccountPermissions != null)
            {
                if (AccountPermissions.TryGetValue(accountId, out var exact) && exact != null)
                {
                    return exact;
                }

                foreach (var kv in AccountPermissions)
                {
                    if (string.Equals(kv.Key, accountId, StringComparison.OrdinalIgnoreCase) && kv.Value != null)
                    {
                        return kv.Value;
                    }
                }
            }

            return new AgentAccountPermission { AllowReadAndDraft = true, AllowSend = true };
        }

        public void SetAccountPermission(string accountId, bool allowReadAndDraft, bool allowSend)
        {
            if (string.IsNullOrWhiteSpace(accountId)) return;
            AccountPermissions ??= new Dictionary<string, AgentAccountPermission>(StringComparer.OrdinalIgnoreCase);
            AccountPermissions[accountId] = new AgentAccountPermission
            {
                AllowReadAndDraft = allowReadAndDraft,
                AllowSend = allowSend
            };
        }

        public static AgentSettings CreateDefault() => new AgentSettings();
    }

    public enum DraftOrigin
    {
        User = 0,
        Agent = 1,
        Server = 2
    }

    public sealed class MailDraft
    {
        public string Id { get; set; } = Guid.NewGuid().ToString("N");
        public string AccountId { get; set; } = string.Empty;
        public string AccountName { get; set; } = string.Empty;
        public string AccountEmail { get; set; } = string.Empty;
        public DraftOrigin Origin { get; set; } = DraftOrigin.User;
        public string CreatedBy { get; set; } = "ui";
        public string To { get; set; } = string.Empty;
        public string Cc { get; set; } = string.Empty;
        public string Bcc { get; set; } = string.Empty;
        public string Subject { get; set; } = string.Empty;
        public string BodyMarkdown { get; set; } = string.Empty;
        public string? InReplyTo { get; set; }
        public List<string> References { get; set; } = new List<string>();
        public List<string> AttachmentPaths { get; set; } = new List<string>();
        public bool IsReply { get; set; }
        public bool SendAsPlaintextOnly { get; set; }
        public uint? SourceEmailUid { get; set; }
        public MailFolderType? SourceEmailFolder { get; set; }
        public bool IsSyncedToServer { get; set; }
        public uint? ServerUid { get; set; }
        public uint? ServerUidValidity { get; set; }
        public DateTimeOffset CreatedUtc { get; set; } = DateTimeOffset.UtcNow;
        public DateTimeOffset UpdatedUtc { get; set; } = DateTimeOffset.UtcNow;
    }

    public sealed class EncryptedDraftPayload
    {
        [JsonPropertyName("an")]
        public string AccountName { get; set; } = string.Empty;

        [JsonPropertyName("ae")]
        public string AccountEmail { get; set; } = string.Empty;

        [JsonPropertyName("cb")]
        public string CreatedBy { get; set; } = "ui";

        [JsonPropertyName("to")]
        public string To { get; set; } = string.Empty;

        [JsonPropertyName("cc")]
        public string Cc { get; set; } = string.Empty;

        [JsonPropertyName("bcc")]
        public string Bcc { get; set; } = string.Empty;

        [JsonPropertyName("sub")]
        public string Subject { get; set; } = string.Empty;

        [JsonPropertyName("body")]
        public string BodyMarkdown { get; set; } = string.Empty;

        [JsonPropertyName("irt")]
        public string? InReplyTo { get; set; }

        [JsonPropertyName("ref")]
        public List<string>? References { get; set; }

        [JsonPropertyName("att")]
        public List<string>? AttachmentPaths { get; set; }

        [JsonPropertyName("rep")]
        public bool IsReply { get; set; }

        [JsonPropertyName("pln")]
        public bool SendAsPlaintextOnly { get; set; }

        [JsonPropertyName("suid")]
        public uint? SourceEmailUid { get; set; }

        [JsonPropertyName("sfld")]
        public int? SourceEmailFolder { get; set; }
    }

    public sealed class AgentActivityEntry
    {
        public long Id { get; set; }
        public DateTimeOffset TimestampUtc { get; set; }
        public string Source { get; set; } = string.Empty;
        public string Action { get; set; } = string.Empty;
        public string? AccountEmail { get; set; }
        public string Outcome { get; set; } = "allowed";
        public string Summary { get; set; } = string.Empty;
    }

    public sealed class AgentPolicyResult
    {
        public bool Allowed { get; init; }
        public string? DenialReason { get; init; }

        public static AgentPolicyResult Allow() => new AgentPolicyResult { Allowed = true };
        public static AgentPolicyResult Deny(string reason) => new AgentPolicyResult { Allowed = false, DenialReason = reason };
    }

    public enum SendRequestStatus
    {
        PendingApproval = 0,
        ApprovedSending = 1,
        Sent = 2,
        Rejected = 3,
        OpenedAsDraft = 4,
        TimedOut = 5,
        RejectedLocked = 6,
        Failed = 7,
        AutoSent = 8
    }

    public sealed class OutboundAttachmentSnapshot
    {
        public string FilePath { get; set; } = string.Empty;
        public string FileName { get; set; } = string.Empty;
        public long FileSizeBytes { get; set; }
        public bool IsOutsideApprovedFolders { get; set; }
    }

    public sealed class AgentSendRequest
    {
        public string Id { get; set; } = Guid.NewGuid().ToString("N");
        public string AccountId { get; set; } = string.Empty;
        public string AccountName { get; set; } = string.Empty;
        public string AccountEmail { get; set; } = string.Empty;
        public string Source { get; set; } = "mcp";
        public SendRequestStatus Status { get; set; } = SendRequestStatus.PendingApproval;
        public string To { get; set; } = string.Empty;
        public string Cc { get; set; } = string.Empty;
        public string Bcc { get; set; } = string.Empty;
        public string Subject { get; set; } = string.Empty;
        public string BodyMarkdown { get; set; } = string.Empty;
        public string? InReplyTo { get; set; }
        public List<string> References { get; set; } = new List<string>();
        public bool IsReply { get; set; }
        public bool SendAsPlaintextOnly { get; set; }
        public List<OutboundAttachmentSnapshot> Attachments { get; set; } = new List<OutboundAttachmentSnapshot>();
        public bool RequiresExternalAttachmentApproval { get; set; }
        public int RecipientCount { get; set; }
        public string? SourceDraftId { get; set; }
        public DateTimeOffset CreatedUtc { get; set; } = DateTimeOffset.UtcNow;
        public DateTimeOffset ExpiresUtc { get; set; } = DateTimeOffset.UtcNow.AddMinutes(2);
        public DateTimeOffset? ResolvedUtc { get; set; }
        public string? SavedDraftId { get; set; }
        public string? ResultMessage { get; set; }
    }

    public sealed class EncryptedSendRequestPayload
    {
        [JsonPropertyName("an")]
        public string AccountName { get; set; } = string.Empty;

        [JsonPropertyName("ae")]
        public string AccountEmail { get; set; } = string.Empty;

        [JsonPropertyName("to")]
        public string To { get; set; } = string.Empty;

        [JsonPropertyName("cc")]
        public string Cc { get; set; } = string.Empty;

        [JsonPropertyName("bcc")]
        public string Bcc { get; set; } = string.Empty;

        [JsonPropertyName("sub")]
        public string Subject { get; set; } = string.Empty;

        [JsonPropertyName("body")]
        public string BodyMarkdown { get; set; } = string.Empty;

        [JsonPropertyName("irt")]
        public string? InReplyTo { get; set; }

        [JsonPropertyName("ref")]
        public List<string>? References { get; set; }

        [JsonPropertyName("rep")]
        public bool IsReply { get; set; }

        [JsonPropertyName("pln")]
        public bool SendAsPlaintextOnly { get; set; }

        [JsonPropertyName("att")]
        public List<OutboundAttachmentSnapshot>? Attachments { get; set; }

        [JsonPropertyName("sdid")]
        public string? SourceDraftId { get; set; }
    }

    public enum SendDisposition
    {
        Denied = 0,
        AllowSilentAutoSend = 1,
        RequiresDesktopApproval = 2
    }

    public sealed class SendPolicyEvaluation
    {
        public SendDisposition Disposition { get; init; }
        public string? Reason { get; init; }
        public List<string> ParsedRecipients { get; init; } = new List<string>();
        public List<OutboundAttachmentSnapshot> Attachments { get; init; } = new List<OutboundAttachmentSnapshot>();
        public bool RequiresExternalAttachmentApproval { get; init; }
    }
}
