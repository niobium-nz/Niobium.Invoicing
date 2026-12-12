using Microsoft.Azure.Functions.Worker;
using Niobium.Invoicing.Authentication;

namespace Niobium.Invoicing.Server;

public sealed class InvoiceMcpOAuthCleanup(OAuthTransactionRetention? retention = null)
{
    [Function(nameof(InvoiceMcpOAuthCleanup))]
    public async Task Run([TimerTrigger("0 * * * * *")] TimerInfo _, CancellationToken cancellationToken)
    {
        if (retention != null)
            await retention.DeleteExpiredAsync(cancellationToken);
    }
}
