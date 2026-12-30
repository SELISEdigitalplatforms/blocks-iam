using Blocks.Genesis;
using Iam.DomainService.AccessGrant;
using Iam.DomainService.Shared.Entities;
using Iam.DomainService.Users;
using Microsoft.AspNetCore.Mvc;

namespace Api.Controllers
{
    /// <summary>The tenant's email rules for new accounts: allowed domains and addresses, and only-these-domains.</summary>
    [ApiController]
    [Route("iam/email-rules")]
    public class EmailRulesController : ControllerBase
    {
        private readonly ITenantEmailRulesService _emailRules;

        public EmailRulesController(ITenantEmailRulesService emailRules)
        {
            _emailRules = emailRules;
        }

        [HttpGet]
        [ProtectedEndPoint("blocks-iam::iam::mutate-tenant-configs")]
        public Task<GetTenantEmailRulesResponse> Get() => _emailRules.GetAsync();

        [HttpPost]
        [ProtectedEndPoint("blocks-iam::iam::mutate-tenant-configs")]
        public async Task<IActionResult> Save([FromBody] TenantEmailRules request)
        {
            var result = await _emailRules.SaveAsync(request);
            if (result.IsSuccess)
            {
                return Ok(result);
            }

            return AccessGrantErrors.IsGrantNotAllowed(result.Errors)
                ? StatusCode(StatusCodes.Status403Forbidden, result)
                : BadRequest(result);
        }
    }
}
