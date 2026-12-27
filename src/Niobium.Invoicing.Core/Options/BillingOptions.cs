namespace Niobium.Invoicing.Options;

/// <summary>
/// Configuration for invoice persistence and public links.
/// </summary>
public class BillingOptions
{
    /// <summary>Enables managed link issuance for newly prepared invoices.</summary>
    public bool ManagedRecipientLinksEnabled
    {
        get; set;
    }

    /// <summary>Restricts an enabled rollout to these billers when the list is populated.</summary>
    public Guid[] ManagedRecipientLinkBillerAllowlist { get; set; } = [];

    /// <summary>Version used when creating a managed link credential.</summary>
    public int RecipientLinkKeyVersion { get; set; } = 1;

    /// <summary>Versioned secrets used to derive managed-link signing keys.</summary>
    public Dictionary<int, string> RecipientLinkSigningSecrets { get; set; } = [];

    /// <summary>
    /// High-entropy secret used in full for new invoice-link tokens. Existing saved tokens are reused
    /// without this value being involved in validation. History continuations use a separate
    /// cryptographic purpose with this secret and expire independently of public invoice links.
    /// </summary>
    public required string InvoiceTokenSecretSalt
    {
        get; set;
    }
    /// <summary>
    /// Public base URL used to construct invoice links; combined with biller, invoice ID and token.
    /// </summary>
    public required string GetInvoiceEndpoint
    {
        get; set;
    }

    /// <summary>Selects biller-scoped line storage for ordinary new invoices; false or absent uses legacy storage.</summary>
    public bool UseBillerScopedItemsForNewInvoices
    {
        get; set;
    }
}
