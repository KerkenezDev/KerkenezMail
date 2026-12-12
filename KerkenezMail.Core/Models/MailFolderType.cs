using System;

namespace KerkenezMail.Models
{
    public enum MailFolderType
    {
        Inbox,
        Sent,
        Archive,
        Spam,
        Trash
    }

    public static class MailFolderExtensions
    {
        /// <summary>
        /// Optional UI localization hook set by the desktop application at startup.
        /// </summary>
        public static Func<MailFolderType, string>? DisplayNameResolver { get; set; }

        public static string GetDisplayName(this MailFolderType folder)
        {
            if (DisplayNameResolver != null)
            {
                return DisplayNameResolver(folder);
            }

            return folder switch
            {
                MailFolderType.Inbox => "Inbox",
                MailFolderType.Sent => "Sent",
                MailFolderType.Archive => "Archived",
                MailFolderType.Spam => "Spam",
                MailFolderType.Trash => "Trash",
                _ => folder.ToString()
            };
        }

        public static string GetIconGlyph(this MailFolderType folder) => folder switch
        {
            MailFolderType.Inbox => "\uE715",    // Mail (Inbox)
            MailFolderType.Sent => "\uE89C",     // Sent
            MailFolderType.Archive => "\uE7B8",  // Archive
            MailFolderType.Spam => "\uE7BA",     // Spam / Junk
            MailFolderType.Trash => "\uE74D",    // Trash bin
            _ => "\uE715"
        };
    }
}
