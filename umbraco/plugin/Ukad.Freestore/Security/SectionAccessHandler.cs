using Microsoft.AspNetCore.Authorization;
using Umbraco.Cms.Core.Security.Authorization;

namespace Ukad.Freestore.Security;

/// <summary>Satisfied when the current backoffice user may open at least one of <see cref="Sections"/>.</summary>
public sealed class SectionAccessRequirement : IAuthorizationRequirement
{
    public SectionAccessRequirement(params string[] sections) => Sections = sections;

    public IReadOnlyCollection<string> Sections { get; }
}

/// <summary>
/// Umbraco's own handler for its section policies is internal, so this does the same thing: resolve
/// the Umbraco user behind the principal and look at the sections its user groups allow. Reading the
/// user (not a claim in the token) means removing a section from a group takes effect on the next
/// request.
/// </summary>
public sealed class SectionAccessHandler : AuthorizationHandler<SectionAccessRequirement>
{
    private readonly IAuthorizationHelper _authorizationHelper;

    public SectionAccessHandler(IAuthorizationHelper authorizationHelper)
        => _authorizationHelper = authorizationHelper;

    protected override Task HandleRequirementAsync(AuthorizationHandlerContext context, SectionAccessRequirement requirement)
    {
        if (_authorizationHelper.TryGetUmbracoUser(context.User, out var user)
            && user.AllowedSections.Any(requirement.Sections.Contains))
        {
            context.Succeed(requirement);
        }

        return Task.CompletedTask;
    }
}
