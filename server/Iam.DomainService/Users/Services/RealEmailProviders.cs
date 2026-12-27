namespace Iam.DomainService.Users
{
    /// <summary>
    /// Real mailbox providers that must never be refused as throwaway. The daily refresh never adds
    /// them (or a sub-domain of them) to the list, and the weak-sign log skips them. The migration tool
    /// keeps the same list in data/real-providers.txt.
    /// </summary>
    public static class RealEmailProviders
    {
        private static readonly HashSet<string> Domains = new(StringComparer.Ordinal)
        {
            "gmail.com", "googlemail.com", "google.com", "outlook.com", "hotmail.com", "hotmail.co.uk", "hotmail.fr",
            "hotmail.de", "hotmail.it", "hotmail.es", "live.com", "live.co.uk", "live.fr", "msn.com", "windowslive.com",
            "office365.com", "microsoft.com", "yahoo.com", "yahoo.co.uk", "yahoo.fr", "yahoo.de", "yahoo.co.jp",
            "yahoo.co.in", "ymail.com", "rocketmail.com", "aol.com", "aim.com", "icloud.com", "me.com", "mac.com",
            "privaterelay.appleid.com", "proton.me", "protonmail.com", "protonmail.ch", "pm.me", "tutanota.com",
            "tutanota.de", "tuta.io", "gmx.com", "gmx.net", "gmx.de", "gmx.at", "gmx.ch", "web.de", "t-online.de",
            "freenet.de", "mail.com", "zoho.com", "zohomail.com", "yandex.com", "yandex.ru", "ya.ru", "mail.ru",
            "inbox.ru", "list.ru", "bk.ru", "rambler.ru", "qq.com", "163.com", "126.com", "yeah.net", "sina.com",
            "sohu.com", "aliyun.com", "naver.com", "daum.net", "hanmail.net", "fastmail.com", "fastmail.fm", "hey.com",
            "duck.com", "orange.fr", "wanadoo.fr", "free.fr", "laposte.net", "sfr.fr", "libero.it", "virgilio.it",
            "tiscali.it", "comcast.net", "verizon.net", "att.net", "sbcglobal.net", "bellsouth.net", "cox.net",
            "charter.net", "earthlink.net", "btinternet.com", "sky.com", "virginmedia.com", "rediffmail.com",
            "seznam.cz", "wp.pl", "o2.pl", "onet.pl", "interia.pl", "bigpond.com", "optusnet.com.au", "shaw.ca",
            "rogers.com", "sympatico.ca", "uol.com.br", "bol.com.br", "terra.com.br", "hushmail.com", "mailbox.org",
            "posteo.de", "posteo.net", "runbox.com", "startmail.com"
        };

        /// <summary>True when the stored-form domain is a real provider or a sub-domain of one.</summary>
        public static bool Contains(string domain) =>
            EmailDomainRules.ParentDomains(domain).Any(Domains.Contains);
    }
}
