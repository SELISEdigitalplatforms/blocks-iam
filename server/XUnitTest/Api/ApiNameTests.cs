using System.Reflection;
using Api.Controllers;
using FluentAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;

namespace XUnitTest.ApiTests;

/// <summary>
/// #819 §6.6 and §6.7: the API names that projects can protect with the shared captcha and MFA check. The list is
/// the contract with the rules of blocks-os; adding, renaming or moving a name means changing this list on purpose.
/// </summary>
public sealed class ApiNameTests
{
    /// <summary>Name, method and route (with the <c>api</c> prefix) of every named API, exactly as in §6.6.</summary>
    public static readonly (string Name, string Action, string Method, string Route)[] Expected =
    [
        ("iam.user.list", "IamController.GetUsers", "POST", "/api/iam/users"),
        ("iam.user.create", "IamController.CreateUser", "POST", "/api/iam/users/create"),
        ("iam.user.update", "IamController.UpdateUser", "POST", "/api/iam/users/{id}"),
        ("iam.user.activate", "IamController.ActivateUser", "POST", "/api/iam/users/activate"),
        ("iam.user.deactivate", "IamController.DeactivateUser", "POST", "/api/iam/users/deactivate"),
        ("iam.user.import", "BatchController.SubmitUsers", "POST", "/api/iam/batch/users"),
        ("iam.user.reset-password", "UserPasswordResetController.SendResetMail", "POST", "/api/iam/users/reset-password"),
        ("iam.user-access.update", "IamController.UpdateUserAccessControl", "POST", "/api/iam/users/access"),
        ("iam.user-access.revoke", "IamController.RevokeUserAccessControl", "POST", "/api/iam/users/revoke-access"),
        ("iam.user-roles.change", "IamController.SubmitBulkRoleChange", "POST", "/api/iam/users/roles/bulk"),
        ("iam.my-account.update", "IamController.UpdateMyAccount", "POST", "/api/iam/me"),
        ("iam.my-account.change-password", "AuthenticationController.UpdatePassword", "POST", "/api/auth/change-password"),
        ("iam.session.revoke", "SecurityController.RevokeSession", "POST", "/api/security/sessions/{sessionId}/revoke"),
        ("iam.role.update", "IamController.UpdateRole", "POST", "/api/iam/roles/update"),
        ("iam.role.archive", "IamController.ArchiveRole", "DELETE", "/api/iam/roles/{id}"),
        ("iam.permission.create", "IamController.CreatePermission", "POST", "/api/iam/permissions/create"),
        ("iam.permission.update", "IamController.UpdatePermission", "POST", "/api/iam/permissions/{id}"),
        ("iam.permission.archive", "IamController.ArchivePermission", "DELETE", "/api/iam/permissions/{id}"),
        ("iam.organization.create", "IamController.CreateOrganization", "POST", "/api/iam/organizations/create"),
        ("iam.organization.update", "IamController.UpdateOrganization", "POST", "/api/iam/organizations/{id}"),
        ("iam.signup-link.create", "SignupLinksController.Generate", "POST", "/api/iam/signup-links"),
        ("iam.signup-link.revoke", "SignupLinksController.Revoke", "POST", "/api/iam/signup-links/{linkId}/revoke"),
        ("iam.signup-link.revoke-by-configuration", "SignupLinksController.RevokeByConfiguration", "POST", "/api/iam/signup-links/revoke-by-configuration"),
    ];

    private sealed record NamedAction(Type Controller, MethodInfo Action, HttpMethodAttribute Attribute)
    {
        public string Key => $"{Controller.Name}.{Action.Name}";
    }

    private static List<Type> Controllers() =>
        typeof(AuthenticationController).Assembly.GetTypes()
            .Where(t => typeof(ControllerBase).IsAssignableFrom(t) && !t.IsAbstract)
            .ToList();

    private static IEnumerable<MethodInfo> Actions(Type controller) =>
        controller.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);

    private static List<NamedAction> NamedActions() =>
        Controllers()
            .SelectMany(c => Actions(c).SelectMany(m => m.GetCustomAttributes<HttpMethodAttribute>()
                .Where(a => a.Name != null)
                .Select(a => new NamedAction(c, m, a))))
            .ToList();

    private static string RouteOf(NamedAction named)
    {
        var prefix = named.Controller.GetCustomAttribute<RouteAttribute>()?.Template;
        var template = named.Attribute.Template ?? string.Empty;
        return "/api/" + string.Join("/", new[] { prefix, template }.Where(p => !string.IsNullOrEmpty(p)));
    }

    [Fact] // H10, C16
    public void The_named_apis_are_exactly_the_list_of_the_spec()
    {
        NamedActions()
            .Select(n => (n.Attribute.Name!, n.Key, n.Attribute.HttpMethods.Single(), RouteOf(n)))
            .Should().BeEquivalentTo(Expected);
    }

    [Fact] // H10
    public void The_list_has_23_distinct_names()
    {
        Expected.Should().HaveCount(23);
        Expected.Select(e => e.Name).Should().OnlyHaveUniqueItems();
        Expected.Should().OnlyContain(e => e.Name.StartsWith("iam.", StringComparison.Ordinal) && e.Name == e.Name.Trim());
    }

    [Fact] // C15
    public void No_two_actions_share_a_name_compared_without_case()
    {
        var names = NamedActions().Select(n => n.Attribute.Name!).ToList();

        names.GroupBy(n => n, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1).Select(g => g.Key)
            .Should().BeEmpty();
    }

    [Fact] // C15: the comparison itself catches names that differ only in case
    public void The_case_check_catches_a_pair_that_differs_only_in_case()
    {
        new[] { "iam.user.create", "IAM.User.Create" }
            .GroupBy(n => n, StringComparer.OrdinalIgnoreCase).Any(g => g.Count() > 1)
            .Should().BeTrue();
    }

    [Fact] // §6.7: one HTTP method attribute, never anonymous
    public void Every_named_action_has_exactly_one_http_method_and_is_not_anonymous()
    {
        foreach (var named in NamedActions())
        {
            named.Action.GetCustomAttributes<HttpMethodAttribute>().Should().ContainSingle(named.Key);
            named.Attribute.HttpMethods.Should().ContainSingle(named.Key);

            var authorize = named.Action.GetCustomAttributes(true).OfType<IAuthorizeData>()
                .Concat(named.Controller.GetCustomAttributes(true).OfType<IAuthorizeData>());
            authorize.Should().NotBeEmpty($"{named.Key} must need a signed-in caller");
            named.Action.GetCustomAttributes(true).OfType<IAllowAnonymous>().Should().BeEmpty(named.Key);
            named.Controller.GetCustomAttributes(true).OfType<IAllowAnonymous>().Should().BeEmpty(named.Key);
        }
    }

    [Theory] // C16: sign-in, MFA and endpoints that already check captcha or MFA stay unnamed
    [InlineData(typeof(MfaController))]
    [InlineData(typeof(ApiVerificationMfaController))]
    [InlineData(typeof(SignupLinkRedemptionController))]
    public void Controllers_for_sign_in_and_mfa_have_no_names(Type controller)
    {
        Actions(controller).SelectMany(m => m.GetCustomAttributes<HttpMethodAttribute>())
            .Should().OnlyContain(a => a.Name == null);
    }

    [Fact] // C16
    public void Sign_in_and_session_actions_of_the_authentication_controller_stay_unnamed()
    {
        NamedActions().Where(n => n.Controller == typeof(AuthenticationController))
            .Select(n => n.Action.Name).Should().Equal(nameof(AuthenticationController.UpdatePassword));
    }
}
