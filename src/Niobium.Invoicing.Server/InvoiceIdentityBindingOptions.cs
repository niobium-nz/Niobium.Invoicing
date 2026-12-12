using System.Security.Claims;
using Microsoft.Extensions.Options;

namespace Niobium.Invoicing.Server;

/// <summary>Explicit service-owned bindings. An Identity application is not a management group.</summary>
public sealed class InvoiceIdentityBindingOptions
{
    /// <summary>Exact HTTPS resource identifier mapped to this environment’s Invoicing API audience.</summary>
    public string? ExchangeResource { get; set; }

    public InvoiceIdentityBinding[] Bindings { get; set; } = [];

    public bool IsValid() => Bindings != null
        && Bindings.All(b => b != null && b.IdentityApplicationId != Guid.Empty
            && b.IdentitySubjectId != Guid.Empty && b.BillerId != Guid.Empty && b.ManagementGroupId != Guid.Empty
            && (!b.MayCreateMcpDrafts || b.MayReadMcp))
        && Bindings.Select(b => (b.IdentityApplicationId, b.IdentitySubjectId)).Distinct().Count() == Bindings.Length
        && Bindings.GroupBy(b => b.BillerId).All(g => g.Select(b => b.ManagementGroupId).Distinct().Count() == 1);
}

public sealed class InvoiceIdentityBinding
{
    public Guid IdentityApplicationId { get; set; }
    public Guid IdentitySubjectId { get; set; }
    public Guid BillerId { get; set; }
    public Guid ManagementGroupId { get; set; }
    public bool MayReadMcp { get; set; }
    public bool MayCreateMcpDrafts { get; set; }
}

/// <summary>Resolves an already cryptographically validated assertion to Invoicing identities.</summary>
public sealed class InvoiceIdentityResolver(IOptions<InvoiceIdentityBindingOptions> options)
{
    public InvoiceIdentityBinding? Resolve(ClaimsPrincipal assertion)
    {
        ArgumentNullException.ThrowIfNull(assertion);
        InvoiceIdentityBindingOptions configured = options.Value;
        if (!configured.IsValid() || assertion.Identity?.IsAuthenticated != true)
            return null;
        Claim[] users = assertion.FindAll(ClaimTypes.Sid).Take(2).ToArray();
        Claim[] applications = assertion.FindAll(ClaimTypes.GroupSid).Take(2).ToArray();
        if (users.Length != 1 || applications.Length != 1
            || !Guid.TryParse(users[0].Value, out Guid subject)
            || !Guid.TryParse(applications[0].Value, out Guid application))
            return null;
        return configured.Bindings.SingleOrDefault(b => b.IdentityApplicationId == application && b.IdentitySubjectId == subject);
    }
}
