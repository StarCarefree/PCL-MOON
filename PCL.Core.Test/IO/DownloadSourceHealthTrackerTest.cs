using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PCL.Core.IO.Net;

namespace PCL.Core.Test.IO;

[TestClass]
public sealed class DownloadSourceHealthTrackerTest
{
    private const string Primary = "https://primary.example/mod.jar";
    private const string Backup = "https://backup.example/mod.jar";
    private const string Tertiary = "https://tertiary.example/mod.jar";

    [TestMethod]
    public void ConsecutiveFailures_TriggerCooldownAndReorderCandidates()
    {
        long now = 1_000;
        var tracker = new DownloadSourceHealthTracker(() => now);

        tracker.RecordFailure(Primary, new TimeoutException("timeout 1"));
        CollectionAssert.AreEqual(new[] { Primary, Backup }, tracker.OrderCandidates([Primary, Backup]).ToArray());

        tracker.RecordFailure(Primary, new IOException("eof"));
        CollectionAssert.AreEqual(new[] { Backup, Primary }, tracker.OrderCandidates([Primary, Backup]).ToArray());

        // 冷却到期前保持降权，到期后自动恢复原顺序。
        now += 19_999;
        CollectionAssert.AreEqual(new[] { Backup, Primary }, tracker.OrderCandidates([Primary, Backup]).ToArray());

        now += 1;
        CollectionAssert.AreEqual(new[] { Primary, Backup }, tracker.OrderCandidates([Primary, Backup]).ToArray());
    }

    [TestMethod]
    public void ClientErrorsAndCancellation_DoNotTriggerCooldown()
    {
        long now = 1_000;
        var tracker = new DownloadSourceHealthTracker(() => now);

        tracker.RecordFailure(Primary, new HttpRequestException("not found", null, HttpStatusCode.NotFound));
        tracker.RecordFailure(Primary, new HttpRequestException("forbidden", null, HttpStatusCode.Forbidden));
        tracker.RecordFailure(Primary, new OperationCanceledException("canceled"));
        CollectionAssert.AreEqual(new[] { Primary, Backup }, tracker.OrderCandidates([Primary, Backup]).ToArray());
    }

    [TestMethod]
    public void Success_ClearsFailureCountAndCooldownImmediately()
    {
        long now = 1_000;
        var tracker = new DownloadSourceHealthTracker(() => now);

        tracker.RecordFailure(Primary, new TimeoutException("t1"));
        tracker.RecordFailure(Primary, new TimeoutException("t2"));
        CollectionAssert.AreEqual(new[] { Backup, Primary }, tracker.OrderCandidates([Primary, Backup]).ToArray());

        tracker.RecordSuccess(Primary, 1024, 0.1);
        CollectionAssert.AreEqual(new[] { Primary, Backup }, tracker.OrderCandidates([Primary, Backup]).ToArray());
    }

    [TestMethod]
    public void SlowPrimary_PromotesUnprobedOrFasterBackup_FastPrimaryStaysFirst()
    {
        long now = 1_000;
        var tracker = new DownloadSourceHealthTracker(() => now);

        // 主源连续两次低速（< 256 KiB/s）时，优先探索未探测的备源，且更快备源（>= 2 样本）排最前。
        tracker.RecordSuccess(Primary, 300 * 1024, 3.0);
        tracker.RecordSuccess(Primary, 300 * 1024, 3.0);
        CollectionAssert.AreEqual(new[] { Backup, Primary }, tracker.OrderCandidates([Primary, Backup]).ToArray());

        tracker.RecordSuccess(Tertiary, 900 * 1024, 1.0);
        tracker.RecordSuccess(Tertiary, 900 * 1024, 1.0);
        CollectionAssert.AreEqual(new[] { Tertiary, Backup, Primary }, tracker.OrderCandidates([Primary, Backup, Tertiary]).ToArray());

        // 若主源本身足够快（>= 512 KiB/s）且未达到 2 倍差距，保持原顺序。
        var fastTracker = new DownloadSourceHealthTracker(() => now);
        fastTracker.RecordSuccess(Primary, 1024 * 1024, 1.0);
        fastTracker.RecordSuccess(Primary, 1024 * 1024, 1.0);
        fastTracker.RecordSuccess(Backup, 1600 * 1024, 1.0);
        fastTracker.RecordSuccess(Backup, 1600 * 1024, 1.0);
        CollectionAssert.AreEqual(new[] { Primary, Backup }, fastTracker.OrderCandidates([Primary, Backup]).ToArray());
    }

    [TestMethod]
    public void TaskCanceledWithTimeoutInner_TriggersCooldown()
    {
        long now = 1_000;
        var tracker = new DownloadSourceHealthTracker(() => now);

        var timeoutCancel = new System.Threading.Tasks.TaskCanceledException("connect timeout", new TimeoutException("inner"));
        tracker.RecordFailure(Primary, timeoutCancel);
        tracker.RecordFailure(Primary, timeoutCancel);

        CollectionAssert.AreEqual(new[] { Backup, Primary }, tracker.OrderCandidates([Primary, Backup]).ToArray());
    }

    [TestMethod]
    public void SingleSampleAndStaleFailure_DoNotTriggerEarlySwitch()
    {
        long now = 1_000;
        var tracker = new DownloadSourceHealthTracker(() => now);

        // 单样本不足以压制主源。
        tracker.RecordSuccess(Primary, 300 * 1024, 3.0);
        tracker.RecordSuccess(Backup, 1500 * 1024, 1.0);
        CollectionAssert.AreEqual(new[] { Primary, Backup }, tracker.OrderCandidates([Primary, Backup]).ToArray());

        // 超过 TTL 的偶发失败不叠加触发冷却。
        tracker.RecordFailure(Primary, new TimeoutException("old fail"));
        now += 120_001;
        tracker.RecordFailure(Primary, new TimeoutException("new fail"));
        CollectionAssert.AreEqual(new[] { Primary, Backup }, tracker.OrderCandidates([Primary, Backup]).ToArray());
    }

    [TestMethod]
    public void ExpiredSpeedSamples_StopAffectingOrder()
    {
        long now = 1_000;
        var tracker = new DownloadSourceHealthTracker(() => now);

        tracker.RecordSuccess(Primary, 300 * 1024, 4.0);
        tracker.RecordSuccess(Primary, 300 * 1024, 4.0);
        CollectionAssert.AreEqual(new[] { Backup, Primary }, tracker.OrderCandidates([Primary, Backup]).ToArray());

        now += 120_001;
        CollectionAssert.AreEqual(new[] { Primary, Backup }, tracker.OrderCandidates([Primary, Backup]).ToArray());
    }

    [TestMethod]
    public void AllCoolingDown_OrdersByEarliestRecovery()
    {
        long now = 1_000;
        var tracker = new DownloadSourceHealthTracker(() => now);

        tracker.RecordFailure(Primary, new TimeoutException("t1"));
        tracker.RecordFailure(Primary, new TimeoutException("t2"));
        now += 5_000;
        tracker.RecordFailure(Backup, new TimeoutException("t1"));
        tracker.RecordFailure(Backup, new TimeoutException("t2"));

        CollectionAssert.AreEqual(new[] { Primary, Backup }, tracker.OrderCandidates([Backup, Primary]).ToArray());
    }
}
