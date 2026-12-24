using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.DependencyInjection;

namespace Niobium.Invoicing.Server;

public sealed class InvoiceVisualLinkCleanup
{
    [Function(nameof(InvoiceVisualLinkCleanup))]
    public async Task Run([TimerTrigger("0 * * * * *")] TimerInfo _, FunctionContext context,
        CancellationToken cancellationToken)
    {
        InvoiceVisualLinkService service = context.InstanceServices.GetRequiredService<InvoiceVisualLinkService>();
        await service.DeleteExpiredAsync(cancellationToken);
    }
}
