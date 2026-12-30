using Authentication.DomainService.Authentication.RequestModel;
using Blocks.Genesis.Entities.Iam;

namespace Authentication.DomainService.Shared.Services
{
    /// <summary>
    /// The order token lifetimes must have when they are saved: access &lt;= refresh (idle) &lt;= maximum refresh.
    /// Equal is allowed. A refresh token that ends before the access token it renews can never be used.
    /// <para>
    /// Only the two save paths call this. Sign-in and refresh keep working with values stored before the rule
    /// (see <see cref="RefreshTokenLifetimeResolver"/>).
    /// </para>
    /// </summary>
    public static class TokenLifetimeOrder
    {
        private const string AccessName = "access token lifetime";
        private const string RefreshName = "refresh token lifetime";
        private const string MaximumName = "maximum refresh token lifetime";
        private const string RememberMeName = "remember-me refresh token lifetime";

        /// <summary>
        /// The errors of a project's lifetimes, keyed by request field; empty when they are in order.
        /// </summary>
        /// <param name="request">Its lifetimes that are 0 or missing were not sent and keep the stored value.</param>
        /// <param name="current">What is stored now, or null when nothing is.</param>
        /// <param name="updated">What is about to be stored.</param>
        public static Dictionary<string, string> ValidateProject(
            UpdateAuthenticationConfigurationRequest request, IdentityConfiguration? current, IdentityConfiguration updated)
        {
            ArgumentNullException.ThrowIfNull(request);
            ArgumentNullException.ThrowIfNull(updated);

            // Whoever saves something else must not be stopped by lifetimes that were already out of order.
            var before = ProjectMinutes.Of(current);
            var after = ProjectMinutes.Of(updated);
            if (before == after)
            {
                return [];
            }

            var access = new Lifetime(nameof(request.AccessTokenValidForNumberMinutes), AccessName, after.Access, request.AccessTokenValidForNumberMinutes > 0);
            var refresh = new Lifetime(nameof(request.RefreshTokenValidForNumberMinutes), RefreshName, after.Refresh, request.RefreshTokenValidForNumberMinutes > 0);
            var maximum = new Lifetime(nameof(request.AbsoluteRefreshTokenValidForNumberMinutes), MaximumName, after.Maximum, request.AbsoluteRefreshTokenValidForNumberMinutes > 0);
            var rememberMe = new Lifetime(nameof(request.RememberMeRefreshTokenValidForNumberMinutes), RememberMeName, after.RememberMe, request.RememberMeRefreshTokenValidForNumberMinutes > 0);

            var errors = new Dictionary<string, string>();
            RequireAtLeast(errors, refresh, access);
            RequireAtLeast(errors, maximum, refresh);
            RequireAtLeast(errors, rememberMe, access);
            return errors;
        }

        /// <summary>
        /// The errors of one client's lifetimes, keyed by <paramref name="fieldPrefix"/> and field; empty when they
        /// are in order. A field the client leaves empty uses the project value, so that is what is compared.
        /// </summary>
        public static Dictionary<string, string> ValidateClient(
            OidcClientTokenLifetimes client, IdentityConfiguration? project, string fieldPrefix)
        {
            ArgumentNullException.ThrowIfNull(client);

            var fallback = ProjectMinutes.Of(project);
            var access = Own(nameof(client.AccessTokenValidForNumberMinutes), AccessName, client.AccessTokenValidForNumberMinutes, fallback.Access);
            var refresh = Own(nameof(client.RefreshTokenValidForNumberMinutes), RefreshName, client.RefreshTokenValidForNumberMinutes, fallback.Refresh);
            var maximum = Own(nameof(client.AbsoluteRefreshTokenValidForNumberMinutes), MaximumName, client.AbsoluteRefreshTokenValidForNumberMinutes, fallback.Maximum);

            var errors = new Dictionary<string, string>();
            RequireAtLeast(errors, refresh, access);
            RequireAtLeast(errors, maximum, refresh);
            return errors;

            Lifetime Own(string field, string name, int? own, int projectMinutes) =>
                new(fieldPrefix + field, name, own ?? projectMinutes, own.HasValue);
        }

        /// <summary>
        /// True when <paramref name="errors"/> of a project save are about its lifetimes. That endpoint answers 200
        /// with <c>isSuccess: false</c> for its other errors; these are a 400.
        /// </summary>
        public static bool IsProjectLifetimeError(IDictionary<string, string>? errors) =>
            errors is not null
            && (errors.ContainsKey(nameof(UpdateAuthenticationConfigurationRequest.AccessTokenValidForNumberMinutes))
                || errors.ContainsKey(nameof(UpdateAuthenticationConfigurationRequest.RefreshTokenValidForNumberMinutes))
                || errors.ContainsKey(nameof(UpdateAuthenticationConfigurationRequest.AbsoluteRefreshTokenValidForNumberMinutes))
                || errors.ContainsKey(nameof(UpdateAuthenticationConfigurationRequest.RememberMeRefreshTokenValidForNumberMinutes)));

        /// <summary>
        /// The error is put on the field that is too short, or on the other one when only that was sent: it is the
        /// one the caller can correct.
        /// </summary>
        private static void RequireAtLeast(Dictionary<string, string> errors, Lifetime longer, Lifetime shorter)
        {
            if (longer.Minutes >= shorter.Minutes)
            {
                return;
            }

            errors.TryAdd(
                shorter.IsSent && !longer.IsSent ? shorter.Field : longer.Field,
                $"{char.ToUpperInvariant(longer.Name[0])}{longer.Name[1..]} ({longer.Minutes} minutes) must be at least the {shorter.Name} ({shorter.Minutes} minutes).");
        }

        private readonly record struct Lifetime(string Field, string Name, int Minutes, bool IsSent);

        /// <summary>A project's lifetimes as they are used: a missing or non-positive one is the default.</summary>
        private readonly record struct ProjectMinutes(int Access, int Refresh, int Maximum, int RememberMe)
        {
            public static ProjectMinutes Of(IdentityConfiguration? configuration) => new(
                PositiveOr(configuration?.AccessTokenValidForNumberMinutes, IdentityConfiguration.DefaultAccessTokenValidForNumberMinutes),
                PositiveOr(configuration?.RefreshTokenValidForNumberMinutes, IdentityConfiguration.DefaultRefreshTokenValidForNumberMinutes),
                PositiveOr(configuration?.AbsoluteRefreshTokenValidForNumberMinutes, IdentityConfiguration.DefaultAbsoluteRefreshTokenValidForNumberMinutes),
                PositiveOr(configuration?.RememberMeRefreshTokenValidForNumberMinutes, IdentityConfiguration.DefaultRememberMeRefreshTokenValidForNumberMinutes));

            private static int PositiveOr(int? minutes, int fallback) => minutes is > 0 ? minutes.Value : fallback;
        }
    }
}
