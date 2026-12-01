namespace Niobium.Invoicing.Deployment.Tests;

[TestClass]
public sealed class RetainedRestoreHandoffTests
{
    [TestMethod]
    public async Task Failed_restore_preflight_preserves_the_owned_archive_and_copy()
    {
        TaskCompletionSource<int> preflight = new(TaskCreationOptions.RunContinuationsAsynchronously);
        bool cleanupScheduled = false;
        Task restore = DeployedInvoiceTests.CleanupAfterVerifiedRestore(
            () => preflight.Task, _ =>
            {
                cleanupScheduled = true;
                return Task.CompletedTask;
            });

        Assert.IsFalse(cleanupScheduled);
        preflight.SetException(new IOException("The final retained copy read failed."));
        _ = await Assert.ThrowsExactlyAsync<IOException>(() => restore);
        Assert.IsFalse(cleanupScheduled);
    }

    [TestMethod]
    public void Repaired_checkpoint_contents_match_the_retained_rows()
    {
        byte[] rows = """[{"TableName":"Invoice","Row":"1"},{"TableName":"InvoiceItem","Row":"1"}]"""u8.ToArray();
        DeployedInvoiceTests.VerifyRecoverySnapshot(rows, rows.ToArray());
    }

    [TestMethod]
    [DataRow("""[{"TableName":"Invoice","Row":"1"}]""")]
    [DataRow("""[{"TableName":"Invoice","Row":"1"},{"TableName":"InvoiceItem","Row":"2"}]""")]
    public void Partial_or_changed_rows_fail_checkpoint_validation(string observed)
    {
        byte[] rows = """[{"TableName":"Invoice","Row":"1"},{"TableName":"InvoiceItem","Row":"1"}]"""u8.ToArray();
        Assert.ThrowsExactly<InvalidDataException>(() =>
            DeployedInvoiceTests.VerifyRecoverySnapshot(rows, System.Text.Encoding.UTF8.GetBytes(observed)));
    }
}
