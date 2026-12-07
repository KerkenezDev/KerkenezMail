using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace KerkenezMail.Models
{
    /// <summary>
    /// Encrypted JSON payload for lightweight email header/metadata and AI summary fields.
    /// Kept separate from the heavy body payload so folder lists load fast with minimal memory.
    /// </summary>
    public sealed class EncryptedEnvelopePayload
    {
        [JsonPropertyName("s")]
        public string Subject { get; set; } = string.Empty;

        [JsonPropertyName("f")]
        public string Sender { get; set; } = string.Empty;

        [JsonPropertyName("an")]
        public string AccountName { get; set; } = string.Empty;

        [JsonPropertyName("ae")]
        public string AccountEmail { get; set; } = string.Empty;

        [JsonPropertyName("off")]
        public short DateOffsetMinutes { get; set; }

        [JsonPropertyName("mid")]
        public string? MessageId { get; set; }

        [JsonPropertyName("irt")]
        public string? InReplyTo { get; set; }

        [JsonPropertyName("ref")]
        public List<string>? References { get; set; }

        [JsonPropertyName("sum")]
        public string Summary { get; set; } = string.Empty;

        [JsonPropertyName("err")]
        public string? ErrorMessage { get; set; }

        [JsonPropertyName("att")]
        public List<EmailAttachmentInfo>? Attachments { get; set; }
    }

    /// <summary>
    /// Encrypted JSON payload for full email body content, RTF, HTML, and extracted hyperlinks.
    /// Loaded lazily on demand when an email is viewed, summarized, replied to, or exported.
    /// </summary>
    public sealed class EncryptedBodyPayload
    {
        [JsonPropertyName("raw")]
        public string RawBody { get; set; } = string.Empty;

        [JsonPropertyName("htm")]
        public string? HtmlBody { get; set; }

        [JsonPropertyName("cln")]
        public string CleanBody { get; set; } = string.Empty;

        [JsonPropertyName("dsp")]
        public string DisplayBody { get; set; } = string.Empty;

        [JsonPropertyName("rtf")]
        public string? DisplayRtf { get; set; }

        [JsonPropertyName("lnk")]
        public List<EmailLink>? ExtractedLinks { get; set; }
    }

    public readonly struct CachedUidState
    {
        public uint UniqueId { get; init; }
        public bool IsRead { get; init; }
        public bool HasFullBody { get; init; }
        public bool WasNotified { get; init; }
        public bool HasCompletedSummary { get; init; }
    }

    public sealed class MailDbKeyVaultMetadata
    {
        public bool Exists { get; init; }
        public int ActiveKeyId { get; init; }
        public int KeyCount { get; init; }
        public DateTime? LastRotatedUtc { get; init; }
    }

    public sealed class MailDbStats
    {
        public bool Exists { get; init; }
        public int TotalEmails { get; init; }
        public int EmailsWithFullBody { get; init; }
        public Dictionary<MailFolderType, int> FolderCounts { get; init; } = new Dictionary<MailFolderType, int>();
        public long DatabaseSizeBytes { get; init; }
        public int ActiveKeyId { get; init; }
        public int KeyCount { get; init; }
        public DateTime? LastKeyRotationUtc { get; init; }
        public DateTimeOffset? OldestEmailUtc { get; init; }
        public DateTimeOffset? NewestEmailUtc { get; init; }
    }

    public class MailFolderCacheRule
    {
        public bool Enabled { get; set; } = true;

        /// <summary>Retention duration in days by email date. 0 = keep forever.</summary>
        public int RetentionDays { get; set; } = 30;
    }

    public readonly struct MailDbUpsertResult
    {
        public int StoredCount { get; init; }
        public int SkippedByRetentionCount { get; init; }
        public int SkippedInvalidCount { get; init; }
    }

    public class MailDbPruneResult
    {
        public int TotalDeleted { get; set; }
        public Dictionary<MailFolderType, int> DeletedByFolder { get; set; } = new Dictionary<MailFolderType, int>();
    }
}
