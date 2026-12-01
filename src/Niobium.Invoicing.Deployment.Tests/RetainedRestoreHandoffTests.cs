namespace Niobium.Invoicing.Deployment.Tests;

[TestClass]
public sealed class RetainedRestoreHandoffTests
{
    [TestMethod]
    public async Task Failed_restore_preflight_preserves_the_owned_archive_and_copy()
    {
        TaskCompletionSource preflight = new(TaskCreationOptions.RunContinuationsAsynchronously);
        bool cleanupScheduled = false;
        Task restore = DeployedInvoiceTests.ScheduleCleanupAfterRestore(
            () => preflight.Task, () => cleanupScheduled = true);

        Assert.IsFalse(cleanupScheduled);
        preflight.SetException(new IOException("The final retained copy read failed."));
        _ = await Assert.ThrowsExactlyAsync<IOException>(() => restore);
        Assert.IsFalse(cleanupScheduled);
    }
}
