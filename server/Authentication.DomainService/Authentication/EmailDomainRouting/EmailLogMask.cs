namespace Authentication.DomainService.Authentication.EmailDomainRouting
{
    /// <summary>
    /// Masks a typed email or login hint for IAM's own log lines: the whole local part is hidden and
    /// only the domain stays, which may be logged. <c>jdoe@example.com</c> becomes <c>***@example.com</c>.
    /// </summary>
    public static class EmailLogMask
    {
        private const string Hidden = "***";

        public static string Mask(string? value)
        {
            if (string.IsNullOrEmpty(value))
                return string.Empty;

            var at = value.LastIndexOf('@');
            // Control characters (a trailing newline passes the email rule) never reach a log line.
            return at < 0 ? Hidden : Hidden + new string(value[at..].Where(c => !char.IsControl(c)).ToArray());
        }
    }
}
