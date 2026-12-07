using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using MimeKit;
using KerkenezMail.Models;

namespace KerkenezMail.Services
{
    /// <summary>
    /// Unified safety & permission engine enforced identically by both kmail CLI and kmail MCP.
    /// </summary>
    public static class AgentPolicyService
    {
        public const int MaxPendingApprovalQueue = 5;
        public const long MaxTotalOutboundAttachmentBytes = 25L * 1024L * 1024L;

        public static readonly HashSet<string> SafeIncomingAttachmentExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".pdf", ".txt", ".md", ".csv", ".json", ".xml", ".log",
            ".png", ".jpg", ".jpeg", ".gif", ".webp", ".bmp"
        };

        public static readonly HashSet<string> AllowedTriageActions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "mark_read", "mark_unread", "archive", "move_to_inbox", "move_to_trash"
        };

        public static AgentPolicyResult CheckKmailEnabled(AgentSettings settings, bool bypassEnableCheck = false)
        {
            if (settings == null)
            {
                return AgentPolicyResult.Deny("Agent policy configuration could not be loaded.");
            }

            if (!bypassEnableCheck && !settings.KmailEnabled)
            {
                return AgentPolicyResult.Deny("kmail agent access is disabled. Enable it in Kerkenez Mail Settings -> Agent / kmail.");
            }

            return AgentPolicyResult.Allow();
        }

        public static AgentPolicyResult CheckAccountReadAccess(AgentSettings settings, EmailAccount? account)
        {
            if (account == null)
            {
                return AgentPolicyResult.Deny("Target email account was not found.");
            }

            if (!account.IsEnabled)
            {
                return AgentPolicyResult.Deny($"Account '{account.Email}' is disabled in Kerkenez Mail.");
            }

            var perm = settings.GetAccountPermission(account.Id);
            if (!perm.AllowReadAndDraft)
            {
                return AgentPolicyResult.Deny($"Agent read/draft access is disabled for account '{account.Email}' in Settings.");
            }

            return AgentPolicyResult.Allow();
        }

        public static AgentPolicyResult CheckDraftMutationAccess(
            AgentSettings settings,
            EmailAccount? account,
            MailDraft? existingDraft)
        {
            var accountAccess = CheckAccountReadAccess(settings, account);
            if (!accountAccess.Allowed)
            {
                return accountAccess;
            }

            if (existingDraft == null)
            {
                return AgentPolicyResult.Deny("Draft was not found.");
            }

            if (existingDraft.Origin != DraftOrigin.Agent)
            {
                return AgentPolicyResult.Deny(
                    $"Draft '{existingDraft.Id}' is a {existingDraft.Origin} draft. Agents may only modify or delete agent-created drafts.");
            }

            return AgentPolicyResult.Allow();
        }

        public static string NormalizeTriageAction(string? action)
        {
            if (string.IsNullOrWhiteSpace(action)) return string.Empty;
            return action.Trim().ToLowerInvariant().Replace('-', '_');
        }

        public static AgentPolicyResult CheckTriageAction(string? action, MailFolderType sourceFolder)
        {
            string normalized = NormalizeTriageAction(action);

            if (normalized is "delete_permanently" or "expunge" or "empty_trash" or "permanent_delete" or "hard_delete")
            {
                return AgentPolicyResult.Deny("Permanent deletion and IMAP Expunge are permanently blocked for agents.");
            }

            if (!AllowedTriageActions.Contains(normalized))
            {
                return AgentPolicyResult.Deny(
                    $"Unsupported triage action '{action}'. Allowed actions: mark_read, mark_unread, archive, move_to_inbox, move_to_trash.");
            }

            if (normalized == "move_to_trash" && sourceFolder == MailFolderType.Trash)
            {
                return AgentPolicyResult.Deny(
                    "Messages are already in Trash. Permanent deletion from Trash is blocked for agents.");
            }

            return AgentPolicyResult.Allow();
        }

        public static AgentPolicyResult CheckIncomingAttachmentDownload(
            AgentSettings settings,
            string? fileName,
            long fileSizeBytes)
        {
            if (!settings.AllowSafeIncomingAttachmentDownloads)
            {
                return AgentPolicyResult.Deny(
                    "Incoming attachment downloads are disabled by default. Enable safe incoming attachment downloads in Kerkenez Mail Settings -> Agent / kmail.");
            }

            string cleanName = SanitizeSafeFileName(fileName);
            if (string.IsNullOrWhiteSpace(cleanName))
            {
                return AgentPolicyResult.Deny("Attachment filename is empty or invalid.");
            }

            string ext = Path.GetExtension(cleanName);
            if (string.IsNullOrWhiteSpace(ext) || !SafeIncomingAttachmentExtensions.Contains(ext))
            {
                return AgentPolicyResult.Deny(
                    $"Attachment type '{(string.IsNullOrWhiteSpace(ext) ? "(none)" : ext)}' is blocked. Only safe document/image/text formats ({string.Join(", ", SafeIncomingAttachmentExtensions.OrderBy(x => x))}) are permitted.");
            }

            long maxBytes = Math.Max(1, settings.MaxIncomingAttachmentSizeMb) * 1024L * 1024L;
            if (fileSizeBytes > maxBytes)
            {
                return AgentPolicyResult.Deny(
                    $"Attachment size ({fileSizeBytes} bytes) exceeds the configured limit of {settings.MaxIncomingAttachmentSizeMb} MB.");
            }

            return AgentPolicyResult.Allow();
        }

        public static string SanitizeSafeFileName(string? fileName)
        {
            if (string.IsNullOrWhiteSpace(fileName)) return string.Empty;

            // Strip any directory traversal or path components first
            string baseName = Path.GetFileName(fileName.Replace('\\', '/').Trim());
            if (string.IsNullOrWhiteSpace(baseName) || baseName == "." || baseName == "..")
            {
                return string.Empty;
            }

            var invalid = Path.GetInvalidFileNameChars();
            var chars = baseName.Select(c => invalid.Contains(c) ? '_' : c).ToArray();
            string sanitized = new string(chars).Trim('.', ' ');
            return sanitized;
        }

        public static AgentPolicyResult CheckSendPermissionV1()
        {
            return AgentPolicyResult.Deny(
                "Direct email sending is disabled in Milestone 1 (Drafts Only). Use create_draft / 'kmail draft create' so the user can review and send in Kerkenez Mail.");
        }

        public static List<string> ExtractRecipientEmails(string? to, string? cc, string? bcc)
        {
            var results = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (string? field in new[] { to, cc, bcc })
            {
                if (string.IsNullOrWhiteSpace(field)) continue;

                if (InternetAddressList.TryParse(field, out var parsedList))
                {
                    foreach (var mailbox in parsedList.Mailboxes)
                    {
                        if (!string.IsNullOrWhiteSpace(mailbox.Address) && mailbox.Address.Contains('@'))
                        {
                            string normalized = mailbox.Address.Trim().ToLowerInvariant();
                            if (seen.Add(normalized)) results.Add(normalized);
                        }
                    }
                }
                else
                {
                    var parts = field.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries);
                    foreach (var part in parts)
                    {
                        string trimmed = part.Trim();
                        if (MailboxAddress.TryParse(trimmed, out var mb) &&
                            !string.IsNullOrWhiteSpace(mb.Address) &&
                            mb.Address.Contains('@'))
                        {
                            string normalized = mb.Address.Trim().ToLowerInvariant();
                            if (seen.Add(normalized)) results.Add(normalized);
                        }
                    }
                }
            }

            return results;
        }

        public static bool IsRecipientAllowlisted(string? emailAddress, IEnumerable<string>? allowlist)
        {
            if (string.IsNullOrWhiteSpace(emailAddress) || allowlist == null) return false;
            string normalizedEmail = emailAddress.Trim().ToLowerInvariant();
            int atIdx = normalizedEmail.IndexOf('@');
            if (atIdx <= 0 || atIdx == normalizedEmail.Length - 1) return false;

            string domainSuffix = normalizedEmail.Substring(atIdx); // includes leading '@'

            foreach (string rawRule in allowlist)
            {
                if (string.IsNullOrWhiteSpace(rawRule)) continue;
                string rule = rawRule.Trim().ToLowerInvariant();

                if (rule.StartsWith("@", StringComparison.Ordinal))
                {
                    if (rule.Length > 1 && string.Equals(domainSuffix, rule, StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
                else if (rule.Contains('@'))
                {
                    if (string.Equals(normalizedEmail, rule, StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
                else
                {
                    // Plain domain without '@' -> match strictly on '@domain' boundary
                    if (string.Equals(domainSuffix, "@" + rule, StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        public static (bool Allowed, string? DenialReason, List<OutboundAttachmentSnapshot> Snapshots, bool RequiresExternalApproval)
            ValidateOutboundAttachments(AgentSettings settings, IReadOnlyList<string>? attachmentPaths)
        {
            var snapshots = new List<OutboundAttachmentSnapshot>();
            if (attachmentPaths == null || attachmentPaths.Count == 0)
            {
                return (true, null, snapshots, false);
            }

            if (!settings.AllowOutboundAttachments)
            {
                return (false, "Outbound attachments are disabled for agents. Enable them in Kerkenez Mail Settings -> Agent / kmail.", snapshots, false);
            }

            var normalizedFolders = (settings.AllowedOutboundAttachmentFolders ?? new List<string>())
                .Where(f => !string.IsNullOrWhiteSpace(f))
                .Select(NormalizeFolderPrefix)
                .Where(f => !string.IsNullOrEmpty(f))
                .ToList();

            long totalBytes = 0;
            bool anyExternal = false;

            foreach (string rawPath in attachmentPaths)
            {
                if (string.IsNullOrWhiteSpace(rawPath)) continue;

                string fullPath;
                try
                {
                    fullPath = Path.GetFullPath(rawPath.Trim());
                }
                catch
                {
                    return (false, $"Invalid attachment path '{rawPath}'.", snapshots, false);
                }

                if (!File.Exists(fullPath))
                {
                    return (false, $"Attachment file not found: '{fullPath}'.", snapshots, false);
                }

                string canonicalPath = fullPath;
                try
                {
                    var fi = new FileInfo(fullPath);
                    var resolved = File.ResolveLinkTarget(fullPath, returnFinalTarget: true);
                    if (resolved != null)
                    {
                        canonicalPath = Path.GetFullPath(resolved.FullName);
                    }
                    totalBytes += fi.Length;
                    if (totalBytes > MaxTotalOutboundAttachmentBytes)
                    {
                        return (false, $"Total outbound attachment size exceeds the 25 MB limit ({totalBytes} bytes).", snapshots, false);
                    }

                    bool insideApproved = normalizedFolders.Any(prefix =>
                        canonicalPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));

                    if (!insideApproved)
                    {
                        anyExternal = true;
                    }

                    snapshots.Add(new OutboundAttachmentSnapshot
                    {
                        FilePath = canonicalPath,
                        FileName = fi.Name,
                        FileSizeBytes = fi.Length,
                        IsOutsideApprovedFolders = !insideApproved
                    });
                }
                catch (Exception ex)
                {
                    return (false, $"Cannot inspect attachment '{fullPath}': {ex.Message}", snapshots, false);
                }
            }

            return (true, null, snapshots, anyExternal);
        }

        private static string NormalizeFolderPrefix(string folder)
        {
            try
            {
                string full = Path.GetFullPath(folder.Trim()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                return full + Path.DirectorySeparatorChar;
            }
            catch
            {
                return string.Empty;
            }
        }

        public static SendPolicyEvaluation EvaluateSendRequest(
            AgentSettings settings,
            EmailAccount? account,
            string? to,
            string? cc,
            string? bcc,
            IReadOnlyList<string>? attachmentPaths,
            int sentCountLastHour,
            int pendingQueueCount,
            DateTimeOffset? pausedUntilUtc,
            DateTimeOffset nowUtc,
            bool bypassEnableCheck = false)
        {
            var enabledCheck = CheckKmailEnabled(settings, bypassEnableCheck);
            if (!enabledCheck.Allowed)
            {
                return new SendPolicyEvaluation { Disposition = SendDisposition.Denied, Reason = enabledCheck.DenialReason };
            }

            if (pausedUntilUtc.HasValue && pausedUntilUtc.Value > nowUtc)
            {
                return new SendPolicyEvaluation
                {
                    Disposition = SendDisposition.Denied,
                    Reason = $"Agent sending is paused until {pausedUntilUtc.Value.LocalDateTime:HH:mm:ss} after user rejected & paused the queue."
                };
            }

            var readCheck = CheckAccountReadAccess(settings, account);
            if (!readCheck.Allowed)
            {
                return new SendPolicyEvaluation { Disposition = SendDisposition.Denied, Reason = readCheck.DenialReason };
            }

            var perm = settings.GetAccountPermission(account!.Id);
            if (!perm.AllowSend)
            {
                return new SendPolicyEvaluation
                {
                    Disposition = SendDisposition.Denied,
                    Reason = $"Agent sending is disabled for account '{account.Email}' in Settings."
                };
            }

            if (settings.SendMode == AgentSendMode.DraftsOnly)
            {
                return new SendPolicyEvaluation
                {
                    Disposition = SendDisposition.Denied,
                    Reason = "Sending is disabled in Drafts Only mode. Use create_draft / 'kmail draft create' or switch mode in Settings."
                };
            }

            if (string.IsNullOrWhiteSpace(to))
            {
                return new SendPolicyEvaluation
                {
                    Disposition = SendDisposition.Denied,
                    Reason = "At least one recipient in 'To' is required."
                };
            }

            var recipients = ExtractRecipientEmails(to, cc, bcc);
            if (recipients.Count == 0)
            {
                return new SendPolicyEvaluation
                {
                    Disposition = SendDisposition.Denied,
                    Reason = "No valid email addresses could be parsed from To/Cc/Bcc."
                };
            }

            if (recipients.Count > settings.MaxRecipientsPerEmail)
            {
                return new SendPolicyEvaluation
                {
                    Disposition = SendDisposition.Denied,
                    Reason = $"Recipient count ({recipients.Count}) exceeds MaxRecipientsPerEmail ({settings.MaxRecipientsPerEmail})."
                };
            }

            if (sentCountLastHour >= settings.MaxSendsPerHour)
            {
                return new SendPolicyEvaluation
                {
                    Disposition = SendDisposition.Denied,
                    Reason = $"Hourly send rate limit reached ({sentCountLastHour}/{settings.MaxSendsPerHour} sends in the last hour)."
                };
            }

            var attResult = ValidateOutboundAttachments(settings, attachmentPaths);
            if (!attResult.Allowed)
            {
                return new SendPolicyEvaluation
                {
                    Disposition = SendDisposition.Denied,
                    Reason = attResult.DenialReason
                };
            }

            SendDisposition disposition;
            string reason;

            if (settings.SendMode == AgentSendMode.PromptOnSend)
            {
                disposition = SendDisposition.RequiresDesktopApproval;
                reason = "Prompt on Send mode requires desktop user approval.";
            }
            else // TrustedAutoSend
            {
                if (attResult.RequiresExternalApproval)
                {
                    disposition = SendDisposition.RequiresDesktopApproval;
                    reason = "Attachment(s) outside approved folders require explicit desktop approval even in Trusted Auto-Send mode.";
                }
                else if (settings.TrustedRecipientAllowlist.Count > 0 &&
                         recipients.All(r => IsRecipientAllowlisted(r, settings.TrustedRecipientAllowlist)))
                {
                    disposition = SendDisposition.AllowSilentAutoSend;
                    reason = "All recipients match TrustedRecipientAllowlist.";
                }
                else if (settings.AllowUnrestrictedAutoSend)
                {
                    disposition = SendDisposition.AllowSilentAutoSend;
                    reason = "Unrestricted auto-send is enabled.";
                }
                else
                {
                    disposition = SendDisposition.RequiresDesktopApproval;
                    reason = "One or more recipients are outside TrustedRecipientAllowlist; desktop approval required.";
                }
            }

            if (disposition == SendDisposition.RequiresDesktopApproval && pendingQueueCount >= MaxPendingApprovalQueue)
            {
                return new SendPolicyEvaluation
                {
                    Disposition = SendDisposition.Denied,
                    Reason = $"Too many pending send approval requests (max {MaxPendingApprovalQueue}). Resolve or reject existing popups first."
                };
            }

            return new SendPolicyEvaluation
            {
                Disposition = disposition,
                Reason = reason,
                ParsedRecipients = recipients,
                Attachments = attResult.Snapshots,
                RequiresExternalAttachmentApproval = attResult.RequiresExternalApproval
            };
        }
    }
}
