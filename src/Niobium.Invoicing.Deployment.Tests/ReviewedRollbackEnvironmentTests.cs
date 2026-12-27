namespace Niobium.Invoicing.Deployment.Tests;

/// <summary>Credential-free test of the actual child-process boundary, not a live login.</summary>
[TestClass]
public sealed class ReviewedRollbackEnvironmentTests
{
    [TestMethod]
    [DataRow("before",false,false)]
    [DataRow("lost_ack",true,false)]
    [DataRow("confirmed",true,true)]
    public async Task Owned_create_records_attempt_pretransport_and_ack_only_after_success(string disposition,bool attempted,bool acknowledged)
    {
        List<string> events=[];
        Task admission = DeployedInvoiceTests.AdmitSyntheticCreateAsync(
            () => { events.Add("verify"); return disposition=="before" ? Task.FromException(new DeployedInvoiceTests.TestReleaseDriftException()) : Task.CompletedTask; },
            () => events.Add("attempt"),
            () => { events.Add("transport"); return disposition=="lost_ack" ? Task.FromException(new TimeoutException()) : Task.CompletedTask; },
            () => events.Add("ack"));
        if (disposition=="before") await Assert.ThrowsExactlyAsync<DeployedInvoiceTests.TestReleaseDriftException>(()=>admission);
        else if (disposition=="lost_ack") await Assert.ThrowsExactlyAsync<TimeoutException>(()=>admission);
        else await admission;
        CollectionAssert.AreEqual(!attempted ? new[]{"verify"} : acknowledged ? new[]{"verify","attempt","transport","ack"} : new[]{"verify","attempt","transport"},events);
    }

    [TestMethod]
    [DataRow("InvoiceIdAdmissionContract","\"2\"")]
    [DataRow("INVOICEIDADMISSIONCONTRACT","null")]
    [DataRow("ReleasePublisher","\"bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb\"")]
    [DataRow("BilleeWireVersion","2")]
    [DataRow("invoiceIdAdmissionContract","2")]
    [DataRow("invoiceIdAdmissionContract","null")]
    public void Exact_health_refuses_unknown_case_aliases_and_malformed_marker(string field,string value)
    {
        string source=HealthJson;
        using System.Text.Json.JsonDocument document=System.Text.Json.JsonDocument.Parse(source[..^1]+",\""+field+"\":"+value+"}");
        Assert.ThrowsExactly<InvalidOperationException>(()=>DeployedInvoiceTests.ReadTestRelease(document.RootElement));
    }

    [TestMethod]
    public void Exact_health_admits_only_known_numeric_wire_and_exact_marker()
    {
        using System.Text.Json.JsonDocument historical=System.Text.Json.JsonDocument.Parse(HealthJson);
        Assert.IsFalse(DeployedInvoiceTests.ReadTestRelease(historical.RootElement).Restored);
        using System.Text.Json.JsonDocument restored=System.Text.Json.JsonDocument.Parse(HealthJson[..^1]+",\"invoiceIdAdmissionContract\":\"2\"}");
        Assert.IsTrue(DeployedInvoiceTests.ReadTestRelease(restored.RootElement).Restored);
        foreach ((string old,string replacement) in new[]{("\"billeeWireVersion\":2","\"billeeWireVersion\":\"2\""),("\"privatePersistenceVersion\":1","\"privatePersistenceVersion\":true"),("\"mcpOAuthChallengeVersion\":1","\"mcpOAuthChallengeVersion\":2"),("\"releaseAttempt\":\"1\"","\"releaseAttempt\":\"12345\"")})
        {
            using System.Text.Json.JsonDocument invalid=System.Text.Json.JsonDocument.Parse(HealthJson.Replace(old,replacement,StringComparison.Ordinal));
            Assert.ThrowsExactly<InvalidOperationException>(()=>DeployedInvoiceTests.ReadTestRelease(invalid.RootElement));
        }
    }
    private const string HealthJson = """{"status":"ready","commit":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","releasePublisher":"bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb","releaseRun":"123","releaseAttempt":"1","billeeWireVersion":2,"privatePersistenceVersion":1,"mcpOAuthChallengeVersion":1}""";

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void Absent_read_never_discharges_lost_create_acknowledgement(bool terminal)
    {
        bool discharged=false;
        if (!terminal)
            Assert.ThrowsExactly<InvalidOperationException>(()=>DeployedInvoiceTests.DischargeAbsentSyntheticAttempt(false,()=>discharged=true));
        else DeployedInvoiceTests.DischargeAbsentSyntheticAttempt(true,()=>discharged=true);
        Assert.AreEqual(terminal,discharged);
    }

    [TestMethod]
    [DataRow("empty",true)]
    [DataRow("residual_part",false)]
    [DataRow("read_uncertain",false)]
    public async Task Missing_visual_header_discharges_custody_only_after_confirmed_empty_exact_range(string result,bool mayForget)
    {
        bool forgotten=false;
        Task check=DeployedInvoiceTests.ConfirmEmptyVisualLinkRangeAsync(Rows(),()=>forgotten=true);
        if (result=="residual_part") await Assert.ThrowsExactlyAsync<InvalidOperationException>(()=>check);
        else if (result=="read_uncertain") await Assert.ThrowsExactlyAsync<TimeoutException>(()=>check);
        else await check;
        Assert.AreEqual(mayForget,forgotten);

        async IAsyncEnumerable<Azure.Data.Tables.TableEntity> Rows()
        {
            await Task.Yield();
            if (result=="read_uncertain") throw new TimeoutException();
            if (result=="residual_part") yield return new Azure.Data.Tables.TableEntity("AB",new string('A',64)+".0000");
        }
    }

    [TestMethod]
    public async Task Known_drift_inside_shared_delete_escapes_ordinary_failure_collection()
    {
        int checks=0;
        List<int> attempted=[], completed=[];
        List<Exception> failures=[];
        await Assert.ThrowsExactlyAsync<DeployedInvoiceTests.TestReleaseDriftException>(()=>DeployedInvoiceTests.GuardedFixtureCleanupAsync(
            new[]{1,2,3}, ()=> { checks++; return Task.CompletedTask; },
            item=> { attempted.Add(item); return Task.FromException(new DeployedInvoiceTests.TestReleaseDriftException()); },
            item=>completed.Add(item), failures));
        CollectionAssert.AreEqual(new[]{1},attempted);
        Assert.IsEmpty(completed);Assert.IsEmpty(failures);Assert.AreEqual(2,checks);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void Public_drift_receipt_contains_only_aggregate_and_opaque_correlation(bool verified)
    {
        Guid correlation=Guid.NewGuid();
        using System.Text.Json.JsonDocument document=System.Text.Json.JsonDocument.Parse(DeployedInvoiceTests.PublicDriftReceipt(correlation,3,2,verified));
        System.Text.Json.JsonElement root=document.RootElement;
        CollectionAssert.AreEquivalent(new[]{"schema","environment","status","correlation","count","acknowledged","privateCustodyVerified"},root.EnumerateObject().Select(p=>p.Name).ToArray());
        Assert.AreEqual(correlation,root.GetProperty("correlation").GetGuid());
        Assert.AreEqual(verified,root.GetProperty("privateCustodyVerified").GetBoolean());
        using System.Text.Json.JsonDocument unresolved=System.Text.Json.JsonDocument.Parse(DeployedInvoiceTests.PublicDriftReceipt(correlation,3,2,verified,false));
        Assert.AreEqual("fixture_cleanup_unconfirmed",unresolved.RootElement.GetProperty("status").GetString());
    }

    [TestMethod]
    [DataRow(1,0)]
    [DataRow(3,1)]
    public async Task Ordinary_cleanup_stops_on_changed_release_before_any_remaining_delete(int driftCheck,int expectedDeletes)
    {
        int checks=0;
        List<int> deleted=[], completed=[];
        List<Exception> failures=[];
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(()=>DeployedInvoiceTests.GuardedFixtureCleanupAsync(
            new[] {1,2,3}, ()=>++checks == driftCheck ? Task.FromException(new InvalidOperationException("synthetic release drift")) : Task.CompletedTask,
            item=> { deleted.Add(item); return Task.CompletedTask; }, item=>completed.Add(item), failures));
        Assert.AreEqual(expectedDeletes,deleted.Count);
        CollectionAssert.AreEqual(deleted,completed);
        Assert.IsEmpty(failures);
    }

    [TestMethod]
    public void Retains_existing_hosted_federation_context_and_strips_all_application_credentials()
    {
        Dictionary<string, string?> fixture = new(StringComparer.Ordinal)
        {
            ["PATH"] = "fictional-path",
            ["AZD_CONFIG_DIR"] = "fictional-azd-configuration",
            ["GITHUB_ACTIONS"] = "true",
            ["GITHUB_REF"] = "refs/heads/main",
            ["ROLLBACK_SELECTION"] = "fictional reviewed selection",
            ["ACTIONS_ID_TOKEN_REQUEST_TOKEN"] = "synthetic-request-context",
            ["ACTIONS_ID_TOKEN_REQUEST_URL"] = "https://fictional-identity.example.invalid/token",
            ["TEST_MCP_OAUTH_CLIENT_SECRET"] = "not-a-real-secret",
            ["TEST_STORAGE_KEY"] = "not-a-real-key",
            ["AZURE_CLIENT_SECRET"] = "not-a-real-secret",
            ["MCP_OAUTH_CLIENT_SECRET"] = "not-a-real-secret",
            ["GITHUB_TOKEN"] = "not-a-real-token",
            ["ACTIONS_ID_TOKEN_REQUEST_TOKEN_EXTRA"] = "not-a-real-token",
        };
        ReviewedRollbackEnvironment.Restrict(fixture);
        CollectionAssert.AreEquivalent(new[]
        {
            "PATH", "AZD_CONFIG_DIR", "GITHUB_ACTIONS", "GITHUB_REF", "ROLLBACK_SELECTION",
            "ACTIONS_ID_TOKEN_REQUEST_TOKEN", "ACTIONS_ID_TOKEN_REQUEST_URL",
        }, fixture.Keys.ToArray());
        Assert.AreEqual("synthetic-request-context", fixture["ACTIONS_ID_TOKEN_REQUEST_TOKEN"]);
        Assert.AreEqual("https://fictional-identity.example.invalid/token", fixture["ACTIONS_ID_TOKEN_REQUEST_URL"]);
        Assert.AreEqual("fictional-azd-configuration", fixture["AZD_CONFIG_DIR"]);
    }

    [TestMethod]
    [DataRow("ACTIONS_ID_TOKEN_REQUEST_TOKEN", null)]
    [DataRow("ACTIONS_ID_TOKEN_REQUEST_TOKEN", " ")]
    [DataRow("ACTIONS_ID_TOKEN_REQUEST_URL", null)]
    [DataRow("ACTIONS_ID_TOKEN_REQUEST_URL", " ")]
    public void Refuses_missing_federation_context_without_exposing_credentials(string missing, string? value)
    {
        Dictionary<string, string?> fixture = new(StringComparer.Ordinal)
        {
            ["ACTIONS_ID_TOKEN_REQUEST_TOKEN"] = "synthetic-request-context",
            ["ACTIONS_ID_TOKEN_REQUEST_URL"] = "https://fictional-identity.example.invalid/token",
            ["TEST_MCP_OAUTH_CLIENT_SECRET"] = "not-a-real-secret",
        };
        if (value == null) fixture.Remove(missing);
        else fixture[missing] = value;
        InvalidOperationException error = Assert.ThrowsExactly<InvalidOperationException>(() =>
            ReviewedRollbackEnvironment.Restrict(fixture));
        Assert.AreEqual("Reviewed hosted AZD OIDC request context is unavailable.", error.Message);
        Assert.IsFalse(fixture.ContainsKey("TEST_MCP_OAUTH_CLIENT_SECRET"));
    }
}
