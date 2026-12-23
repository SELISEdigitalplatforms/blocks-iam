using System.Diagnostics;
using Authentication.DomainService.Authentication;
using FluentAssertions;

namespace XUnitTest.Auth
{
    /// <summary>
    /// The dummy BCrypt check that is all that is left of the unknown-user guard (SPEC36: no per-name
    /// state for names without a usable account).
    /// </summary>
    public sealed class UnknownUserLoginGuardTests
    {
        [Fact]
        public void DummyCheck_CostsAboutWhatARealCheckCosts_AndNeverMatches()
        {
            var realHash = BCrypt.Net.BCrypt.HashPassword("x"); // default work factor, as stored passwords
            UnknownUserLoginGuard.VerifyAgainstDummy("warm-up", null);

            var real = Stopwatch.StartNew();
            BCrypt.Net.BCrypt.Verify("y", realHash);
            real.Stop();

            var dummy = Stopwatch.StartNew();
            UnknownUserLoginGuard.VerifyAgainstDummy("y", "salt").Should().BeFalse();
            dummy.Stop();

            // Generous bound: timing on a busy test host is noisy, but a skipped BCrypt is ~0 ms.
            dummy.Elapsed.Should().BeGreaterThan(real.Elapsed / 3);
        }

        [Fact]
        public void DummyCheck_BlankPassword_IsSkipped_LikeTheRealCheck()
        {
            var sw = Stopwatch.StartNew();
            UnknownUserLoginGuard.VerifyAgainstDummy("  ", null).Should().BeFalse();
            sw.Elapsed.Should().BeLessThan(TimeSpan.FromMilliseconds(20));
        }

        [Fact]
        public void TheGuardKeepsNoState_ItIsAStaticHelperWithOnlyTheDummyCheck()
        {
            var type = typeof(UnknownUserLoginGuard);
            (type.IsAbstract && type.IsSealed).Should().BeTrue("a static class has no instance to hold state");
            type.GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.DeclaredOnly)
                .Select(m => m.Name).Should().BeEquivalentTo(new[] { nameof(UnknownUserLoginGuard.VerifyAgainstDummy) });
            typeof(Authentication.DomainService.Oidc.Repositories.IamRedisKeys).GetMethod("UnknownLogin").Should().BeNull();
            type.Assembly.GetType("Authentication.DomainService.Authentication.IUnknownUserLoginGuard").Should().BeNull();
        }
    }
}
