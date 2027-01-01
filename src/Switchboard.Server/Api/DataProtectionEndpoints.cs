using System.Security.Claims;
using Switchboard.Server.Security;

namespace Switchboard.Server.Api;

public static class DataProtectionEndpoints
{
    /// <summary>What the console tells the user about encryption and masking. Key ids identify keys, they do not
    /// reveal them, but they are still only shown to admins.</summary>
    public static void MapDataProtection(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/data-protection", (EncryptionState encryption, MaskingPolicy masking, ClaimsPrincipal user) => Results.Ok(new
        {
            encryption = new
            {
                enabled = encryption.Enabled,
                keyId = user.IsInRole(Roles.Admin) ? encryption.KeyId : null,
                previousKeys = user.IsInRole(Roles.Admin) ? encryption.PreviousKeys : (int?)null,
            },
            // encrypted content is not indexed, so the search box only finds control ids, message types and older rows
            fullTextSearch = !encryption.Enabled,
            masked = masking.AppliesTo(user),
        }));
    }
}
