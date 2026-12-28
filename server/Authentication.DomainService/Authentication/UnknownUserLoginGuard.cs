using BCryptNet = BCrypt.Net.BCrypt;

namespace Authentication.DomainService.Authentication
{
    /// <summary>
    /// The dummy-hash check that makes a password sign-in with no stored hash to compare against
    /// (an unknown name, an account that cannot sign in, or a stored hash that cannot be read) cost
    /// what a real check costs. No state is kept for such names: they answer like a wrong password.
    /// </summary>
    public static class UnknownUserLoginGuard
    {
        /// <summary>
        /// Made once per process with the library's default work factor, the same one every new
        /// password hash uses, so verifying against it costs what a real check costs.
        /// </summary>
        private static readonly Lazy<string> Dummy = new(() => BCryptNet.HashPassword(Guid.NewGuid().ToString("N")));

        /// <summary>
        /// A full BCrypt verify that always fails. Used wherever there is no stored hash to check,
        /// so the time taken does not tell whether an account (or a password on it) exists.
        /// A blank password is refused before BCrypt on the real path too, so it is skipped here.
        /// </summary>
        public static bool VerifyAgainstDummy(string? password, string? optionalSalt)
        {
            if (string.IsNullOrWhiteSpace(password))
            {
                return false;
            }

            BCryptNet.Verify(PasswordCredentialVerifier.BuildPasswordMaterial(password, optionalSalt), Dummy.Value);
            return false;
        }
    }
}
