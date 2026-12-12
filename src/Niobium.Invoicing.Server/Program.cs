using Microsoft.Azure.Functions.Worker.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Niobium.Platform;
using Niobium.Invoicing.Server;
using Niobium.Platform.Functions;
using Niobium.Platform.Identity;

// Fail before the Functions host's bootstrap I/O. Recheck the composed settings before registering clients.
using (var environment = new ConfigurationManager())
{
    environment.AddEnvironmentVariables();
    if (!CheckProfileEnvironment(environment)) return 1;
}
FunctionsApplicationBuilder builder = FunctionsApplication.CreateBuilder(args);
if (!CheckProfileEnvironment(builder.Configuration)) return 1;
builder.ConfigureFunctionsWebApplication();
builder.AddInvoicing();
builder.Services.AddOptions<InvoiceIdentityBindingOptions>()
    .Bind(builder.Configuration.GetSection(nameof(InvoiceIdentityBindingOptions)))
    .Validate(options => options.IsValid(), "The Invoicing Identity bindings are invalid.")
    .ValidateOnStart();
builder.Services.AddSingleton<InvoiceIdentityResolver>();
builder.Services.AddTransient<IInvoiceApplicationRoles, InvoiceApplicationRoles>();
builder.Services.AddTransient<InvoiceAccessTokenMiddleware>();
builder.Services.AddInvoiceMcpOAuth(builder.Configuration);
IMiddlewareHost middleware = builder.ToMiddlewareHost();
// Preserve platform error/CORS behavior, then intercept exchange before its generic fallback.
middleware.UsePlatform();
middleware.UseMiddleware<InvoiceAccessTokenMiddleware>();
middleware.UsePlatformIdentity();
builder.Build().Run();
return 0;

static bool CheckProfileEnvironment(IConfiguration configuration)
{
    try
    {
        IdentityProfileEnvironment.Validate(configuration);
        return true;
    }
    catch (InvalidOperationException exception)
    {
        Console.Error.WriteLine(exception.Message);
        return false;
    }
}
