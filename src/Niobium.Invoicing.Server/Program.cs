using Microsoft.Azure.Functions.Worker.Builder;
using Microsoft.Extensions.Hosting;
using Niobium.Invoicing.Server;
using Niobium.Invoicing.Server.Authentication;
using Niobium.Platform.Functions;
using Niobium.Platform.Identity;

FunctionsApplicationBuilder builder = FunctionsApplication.CreateBuilder(args);
builder.ConfigureFunctionsWebApplication();
builder.AddInvoicing();
builder.Services.AddInvoiceOAuth();
builder.ToMiddlewareHost().UseMiddleware<InvoiceTokenExchangeGuard>();
builder.ToMiddlewareHost().UsePlatformIdentity();
builder.Build().Run();
