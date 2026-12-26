using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Azure;
using Azure.Data.Tables;

namespace Niobium.Invoicing.Deployment.Tests;

public sealed partial class DeployedInvoiceTests
{
    [TestMethod]
    public async Task Deployed_operator_administration_uses_actual_shared_authority_and_exact_synthetic_receipts()
    {
        // A separate, fresh pair of synthetic TEST subjects. Class initialization
        // requires this exact deployed TEST commit, TEST storage and TEST Identity.
        // Never run on PROD or any previously configured user or Role row.
        Assert.AreEqual("test", Required("TEST_ENVIRONMENT"));
        Assert.AreEqual(Required("TEST_EXPECTED_COMMIT"),verifiedTestCommit);
        const string origin = "https://test.api.invoicing.niobium.co.nz";
        const string adminRole = "INVOICING.OPERATIONS.ADMIN";
        const string readerRole = "INVOICING.OPERATIONS.READ";
        using HttpClient browser = new(new HttpClientHandler { AllowAutoRedirect=false, UseCookies=false })
        {
            BaseAddress = new Uri(origin), Timeout=TimeSpan.FromSeconds(40)
        };
        using HttpResponseMessage page=await browser.GetAsync("/operations/entitlements");
        Assert.AreEqual(HttpStatusCode.OK,page.StatusCode);
        Assert.IsTrue(page.Headers.CacheControl?.NoStore==true);
        StringAssert.Contains(await page.Content.ReadAsStringAsync(),"id=\"entitlement-admin\"");

        RegistrationFixture admin=await CreateBiller();
        RegistrationFixture selected=await CreateBiller();
        Assert.IsTrue(admin.User!=Guid.Empty && selected.User!=Guid.Empty && admin.User!=selected.User);
        TableClient roles=tables.GetTableClient("Role");
        TableClient ledger=tables.GetTableClient("RoleProvisioningOperation");
        string partition=admin.Application.ToString("D"), adminKey=admin.User.ToString("D"), subjectKey=selected.User.ToString("D");
        Assert.IsFalse((await roles.GetEntityIfExistsAsync<TableEntity>(partition,adminKey)).HasValue);
        Assert.IsFalse((await roles.GetEntityIfExistsAsync<TableEntity>(partition,subjectKey)).HasValue);
        Guid grant=Guid.NewGuid(), revoke=Guid.NewGuid();
        foreach (Guid operation in new[]{grant,revoke})
            Assert.IsFalse((await ledger.GetEntityIfExistsAsync<TableEntity>(partition,operation.ToString("D"))).HasValue);
        string ordinary=await ExchangeRegisteredAsync(admin);
        using (HttpResponseMessage denied=await Send("read",new {subject=selected.User},ordinary))
            Assert.AreEqual(HttpStatusCode.Forbidden,denied.StatusCode);
        bool seedAttempted=false;
        try
        {
            seedAttempted=true;
            await roles.AddEntityAsync(new TableEntity(partition,adminKey){["Roles"]=adminRole});
            string token=await PageSignIn(admin);
            using (HttpResponseMessage wrongOrigin=await Send("read",new {subject=selected.User},token,"https://foreign.example.invalid"))
                Assert.AreEqual(HttpStatusCode.Forbidden,wrongOrigin.StatusCode);
            using (HttpResponseMessage unknown=await Send("read",new {subject=Guid.NewGuid()},token))
                Assert.AreEqual(HttpStatusCode.Forbidden,unknown.StatusCode);
            using (HttpResponseMessage self=await Send("read",new {subject=admin.User},token))
                Assert.AreEqual(HttpStatusCode.BadRequest,self.StatusCode);
            using (HttpResponseMessage extra=await Send("read",new {subject=selected.User,role=adminRole},token))
                Assert.AreEqual(HttpStatusCode.BadRequest,extra.StatusCode);

            using JsonDocument observed=await Success("read",new {subject=selected.User},token,"Read");
            Assert.IsFalse(observed.RootElement.GetProperty("assigned").GetBoolean());
            Assert.AreEqual(JsonValueKind.Null,observed.RootElement.GetProperty("version").ValueKind);
            object first=new {subject=selected.User,operationId=grant,action="grant",expectedVersion=(string?)null};
            using JsonDocument applied=await Success("change",first,token,"Applied");
            Assert.AreEqual(grant,applied.RootElement.GetProperty("operationId").GetGuid());
            string version=applied.RootElement.GetProperty("version").GetString()
                ?? throw new InvalidOperationException("Missing opaque role result version.");
            using JsonDocument exact=await Success("change",first,token,"Applied");
            Assert.AreEqual(version,exact.RootElement.GetProperty("version").GetString());
            using JsonDocument receipt=await Success("reconcile",new {subject=selected.User,operationId=grant},token,"Applied");
            Assert.AreEqual(version,receipt.RootElement.GetProperty("version").GetString());
            using (HttpResponseMessage reader=await IncidentAccess(await ExchangeRegisteredAsync(selected)))
                Assert.AreEqual(HttpStatusCode.OK,reader.StatusCode);

            using JsonDocument removed=await Success("change",new {subject=selected.User,operationId=revoke,action="revoke",expectedVersion=version},token,"Applied");
            Assert.AreEqual(revoke,removed.RootElement.GetProperty("operationId").GetGuid());
            using (HttpResponseMessage reader=await IncidentAccess(await ExchangeRegisteredAsync(selected)))
                Assert.AreEqual(HttpStatusCode.Forbidden,reader.StatusCode);

            // Reuse the same previously issued admin bearer after its private stored
            // synthetic membership is removed. The hosting middleware and actual
            // shared current-authority check must no longer permit administration.
            var currentAdmin=(await roles.GetEntityAsync<TableEntity>(partition,adminKey)).Value;
            Assert.AreEqual(adminRole,currentAdmin.GetString("Roles"));
            Assert.AreNotEqual(ETag.All,currentAdmin.ETag);
            await roles.DeleteEntityAsync(partition,adminKey,currentAdmin.ETag);
            using (HttpResponseMessage stale=await Send("read",new {subject=selected.User},token))
                Assert.AreEqual(HttpStatusCode.Forbidden,stale.StatusCode);
        }
        finally
        {
            // Only this exact new target and the two exact operation IDs, checked
            // against actor/subject/role/receipt marker and ETag. Retain any
            // unrecognized row or uncertain ownership for private reconciliation.
            try
            {
                var target=await roles.GetEntityIfExistsAsync<TableEntity>(partition,subjectKey);
                if(target.HasValue)
                {
                    TableEntity row=target.Value!;
                    Guid? marker=row.GetGuid("LastProvisioningOperation");
                    Assert.IsTrue((marker==grant||marker==revoke) &&
                        (String.IsNullOrEmpty(row.GetString("Roles"))||row.GetString("Roles")==readerRole) && row.ETag!=ETag.All,
                        "Unrecognized synthetic target Role retained.");
                    await roles.DeleteEntityAsync(partition,subjectKey,row.ETag);
                    Assert.IsFalse((await roles.GetEntityIfExistsAsync<TableEntity>(partition,subjectKey)).HasValue);
                }
                foreach(Guid operation in new[]{grant,revoke})
                {
                    string rowKey=operation.ToString("D");
                    var found=await ledger.GetEntityIfExistsAsync<TableEntity>(partition,rowKey);
                    if(!found.HasValue) continue;
                    TableEntity row=found.Value!;
                    Assert.IsTrue(row.GetGuid("Actor")==admin.User && row.GetGuid("Subject")==selected.User
                        && row.GetString("Role")==readerRole && row.ETag!=ETag.All,
                        "Unrecognized synthetic authority receipt retained.");
                    await ledger.DeleteEntityAsync(partition,rowKey,row.ETag);
                    Assert.IsFalse((await ledger.GetEntityIfExistsAsync<TableEntity>(partition,rowKey)).HasValue);
                }
            }
            finally
            {
                if(seedAttempted)
                {
                    var remaining=await roles.GetEntityIfExistsAsync<TableEntity>(partition,adminKey);
                    if(remaining.HasValue)
                    {
                        TableEntity row=remaining.Value!;
                        Assert.IsTrue(row.GetString("Roles")==adminRole && row.ETag!=ETag.All,
                            "Unrecognized synthetic administrator membership retained.");
                        await roles.DeleteEntityAsync(partition,adminKey,row.ETag);
                        Assert.IsFalse((await roles.GetEntityIfExistsAsync<TableEntity>(partition,adminKey)).HasValue);
                    }
                }
            }
        }

        async Task<RegistrationFixture> CreateBiller()
        {
            RegistrationFixture account=await RegistrationFixture.StartAsync(FirstApplication);
            string assertion=await account.AssertionAsync();
            using HttpRequestMessage register=new(HttpMethod.Post,"/biller/registration")
            {
                Content=JsonContent.Create(new {businessName="Synthetic TEST role authority",country="NZ",currency="NZD",culture="en-NZ",timeZone="Pacific/Auckland"})
            };
            register.Headers.Authorization=new AuthenticationHeaderValue("Bearer",assertion);
            register.Headers.Add("X-Invoicing-Application",account.Application.ToString("D"));
            using HttpResponseMessage result=await browser.SendAsync(register);
            Assert.AreEqual(HttpStatusCode.Created,result.StatusCode);
            return account;
        }
        async Task<string> PageSignIn(RegistrationFixture account)
        {
            Dictionary<string,string> fields=new(){["application"]=account.Application.ToString("D")};
            account.AddEmail(fields);
            using HttpRequestMessage request=new(HttpMethod.Post,"/operations/challenge"){Content=JsonContent.Create(fields)};
            request.Headers.Add("Origin",origin);request.Headers.Add("Sec-Fetch-Site","same-origin");
            using HttpResponseMessage challenge=await browser.SendAsync(request);
            Assert.AreEqual(HttpStatusCode.Accepted,challenge.StatusCode);
            using JsonDocument envelope=JsonDocument.Parse(await challenge.Content.ReadAsStreamAsync());
            Guid id=envelope.RootElement.GetProperty("challengeId").GetGuid();
            fields.Add("challenge",id.ToString("D"));
            await account.AddOperationsCodeAsync(fields,id);
            using HttpResponseMessage session=await Send("session",fields,null);
            Assert.AreEqual(HttpStatusCode.OK,session.StatusCode);
            Assert.IsTrue(session.Headers.CacheControl?.NoStore==true);
            await account.ConfirmRedemptionAsync();
            using JsonDocument result=JsonDocument.Parse(await session.Content.ReadAsStreamAsync());
            Assert.HasCount(1,result.RootElement.EnumerateObject().ToArray());
            return result.RootElement.GetProperty("accessToken").GetString()!;
        }
        async Task<HttpResponseMessage> Send(string action,object value,string? token,string requestOrigin=origin)
        {
            using HttpRequestMessage request=new(HttpMethod.Post,"/operations/entitlements/"+action){Content=JsonContent.Create(value)};
            request.Headers.Add("Origin",requestOrigin);
            request.Headers.Add("Sec-Fetch-Site","same-origin");
            if(token!=null) request.Headers.Authorization=new AuthenticationHeaderValue("Bearer",token);
            return await browser.SendAsync(request);
        }
        async Task<JsonDocument> Success(string action,object value,string token,string outcome)
        {
            using HttpResponseMessage response=await Send(action,value,token);
            Assert.AreEqual(HttpStatusCode.OK,response.StatusCode);
            Assert.IsTrue(response.Headers.CacheControl?.NoStore==true);
            JsonDocument result=JsonDocument.Parse(await response.Content.ReadAsStreamAsync());
            Assert.AreEqual(outcome,result.RootElement.GetProperty("outcome").GetString());
            return result;
        }
        async Task<HttpResponseMessage> IncidentAccess(string token)
        {
            using HttpRequestMessage request=new(HttpMethod.Get,"/operations/access");
            request.Headers.Authorization=new AuthenticationHeaderValue("Bearer",token);
            return await browser.SendAsync(request);
        }
    }
}
