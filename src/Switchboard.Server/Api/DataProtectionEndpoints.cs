using System.Security.Claims;
using Switchboard.Server.Security;

namespace Switchboard.Server.Api;

public static class DataProtectionEndpoints
{
    /// <summary>What the console tells the user about encryption and masking. Key ids identify keys, they do not
    /// reveal them, but they are still only shown to admins.</summary>
    public static void MapDataProtection(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/data-protection", (EncryptionState encryption, MaskingPolicy masking, ClaimsPrincipal user) =>
        {
            var masked = masking.AppliesTo(user);
            return Results.Ok(new
            {
                encryption = new
                {
                    enabled = encryption.Enabled,
                    keyId = user.IsInRole(Roles.Admin) ? encryption.KeyId : null,
                    previousKeys = user.IsInRole(Roles.Admin) ? encryption.PreviousKeys : (int?)null,
                },
                // encrypted content is not indexed, and masked roles may not search behind the mask: either way the
                // search box no longer finds names or MRNs in the content
                fullTextSearch = !encryption.Enabled && !masked,
                masked,
            });
        });
    }
}
