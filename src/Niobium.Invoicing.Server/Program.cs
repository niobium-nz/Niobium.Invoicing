using Microsoft.Azure.Functions.Worker.Builder;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Niobium.Platform;
using Niobium.Invoicing.Server;
using Niobium.Platform.Functions;
using Niobium.Platform.Identity;

FunctionsApplicationBuilder builder = FunctionsApplication.CreateBuilder(args);
builder.ConfigureFunctionsWebApplication();
builder.AddInvoicing();
builder.Services.AddOptions<InvoiceIdentityBindingOptions>()
    .Bind(builder.Configuration.GetSection(nameof(InvoiceIdentityBindingOptions)))
    .Validate(options => options.IsValid(), "The Invoicing Identity bindings are invalid.")
    .ValidateOnStart();
builder.Services.AddSingleton<InvoiceIdentityResolver>();
builder.Services.AddTransient<IInvoiceApplicationRoles, InvoiceApplicationRoles>();
builder.Services.AddTransient<InvoiceAccessTokenMiddleware>();
IMiddlewareHost middleware = builder.ToMiddlewareHost();
// Preserve platform error/CORS behavior, then intercept exchange before its generic fallback.
middleware.UsePlatform();
middleware.UseMiddleware<InvoiceAccessTokenMiddleware>();
middleware.UsePlatformIdentity();
builder.Build().Run();
