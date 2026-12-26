namespace Niobium.Invoicing.Operations;

/// <summary>Use the existing server's same-tier storage identity and exact read-only incident scope.</summary>
public interface IInvoiceIncidentReader
{
    Task<InvoiceIncidentReport> InspectAsync(InvoiceIncidentTarget target, CancellationToken cancellationToken);
}

