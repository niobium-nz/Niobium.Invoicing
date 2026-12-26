using System.Reflection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Azure.Functions.Worker;

namespace Niobium.Invoicing.Server;

/// <summary>Identifies the deployed binary so integration tests cannot pass against an older release.</summary>
public sealed class DeploymentInfo
{
    [Function(nameof(DeploymentInfo))]
    public IActionResult Run([HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "health")] HttpRequest request)
    {
        AssemblyMetadataAttribute[] metadata = typeof(DeploymentInfo).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().ToArray();
        string? Value(string key) => metadata.SingleOrDefault(attribute => attribute.Key == key)?.Value;
        string? commit = Value("Commit");
        return new OkObjectResult(new
        {
            status = "ready",
            commit,
            // Build-time public provenance, never mutable application settings.
            // A local or pre-custody build has no eligible release receipt.
            releaseRun = Value("ReleaseRun"),
            releaseAttempt = Value("ReleaseAttempt"),
            releasePublisher = Value("ReleasePublisher"),
            billeeWireVersion = 2,
            privatePersistenceVersion = 1,
            mcpOAuthChallengeVersion = 1
        });
    }
}
