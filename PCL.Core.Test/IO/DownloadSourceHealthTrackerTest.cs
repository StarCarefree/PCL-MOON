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

    [TestMethod]
    public void MirrorForbidden_TriggersCooldownWhileGenericHostDoesNot()
    {
        long now = 1_000;
        var tracker = new DownloadSourceHealthTracker(() => now);
        const string mirrorUrl = "https://bmclapi2.bangbang93.com/assets/ab/abcdef";
        const string officialUrl = "https://resources.download.minecraft.net/ab/abcdef";
        var forbidden = new HttpRequestException("forbidden", null, HttpStatusCode.Forbidden);

        tracker.RecordFailure(mirrorUrl, forbidden);
        CollectionAssert.AreEqual(new[] { mirrorUrl, officialUrl }, tracker.OrderCandidates([mirrorUrl, officialUrl]).ToArray());
        tracker.RecordFailure(mirrorUrl, forbidden);
        CollectionAssert.AreEqual(new[] { officialUrl, mirrorUrl }, tracker.OrderCandidates([mirrorUrl, officialUrl]).ToArray());

        // 通用域名连续 2 次 403 仍不触发冷却。
        var genericTracker = new DownloadSourceHealthTracker(() => now);
        genericTracker.RecordFailure(Primary, forbidden);
        genericTracker.RecordFailure(Primary, forbidden);
        CollectionAssert.AreEqual(new[] { Primary, Backup }, genericTracker.OrderCandidates([Primary, Backup]).ToArray());
    }

    [TestMethod]
    public void SlowSmallFilePrimary_SwitchesToUnprobedOrFasterBackup()
    {
        long now = 1_000;
        var tracker = new DownloadSourceHealthTracker(() => now);

        // 样本不足 4 次不切换。
        for (var i = 0; i < 3; i++)
            tracker.RecordSuccess(Primary, 16 * 1024, 0.01, requestElapsedSeconds: 0.7);
        CollectionAssert.AreEqual(new[] { Primary, Backup }, tracker.OrderCandidates([Primary, Backup], expectedSize: 16 * 1024).ToArray());

        tracker.RecordSuccess(Primary, 16 * 1024, 0.01, requestElapsedSeconds: 0.7);
        CollectionAssert.AreEqual(new[] { Backup, Primary }, tracker.OrderCandidates([Primary, Backup], expectedSize: 16 * 1024).ToArray());

        // 大文件请求不受小文件耗时影响。
        CollectionAssert.AreEqual(new[] { Primary, Backup }, tracker.OrderCandidates([Primary, Backup], expectedSize: 512 * 1024).ToArray());

        for (var i = 0; i < 4; i++)
            tracker.RecordSuccess(Tertiary, 16 * 1024, 0.01, requestElapsedSeconds: 0.2);
        CollectionAssert.AreEqual(new[] { Tertiary, Backup, Primary }, tracker.OrderCandidates([Primary, Backup, Tertiary], expectedSize: 16 * 1024).ToArray());

        // 全部备源小文件同样慢时保持原序。
        var allSlow = new DownloadSourceHealthTracker(() => now);
        for (var i = 0; i < 4; i++)
        {
            allSlow.RecordSuccess(Primary, 16 * 1024, 0.01, requestElapsedSeconds: 0.8);
            allSlow.RecordSuccess(Backup, 16 * 1024, 0.01, requestElapsedSeconds: 0.75);
        }
        CollectionAssert.AreEqual(new[] { Primary, Backup }, allSlow.OrderCandidates([Primary, Backup], expectedSize: 16 * 1024).ToArray());

        // 小文件备源若已知大文件极慢，不得被小文件规则误提到队首。
        var mixedTracker = new DownloadSourceHealthTracker(() => now);
        for (var i = 0; i < 4; i++)
        {
            mixedTracker.RecordSuccess(Primary, 512 * 1024, 0.5);
            mixedTracker.RecordSuccess(Primary, 16 * 1024, 0.01, requestElapsedSeconds: 0.7);
            mixedTracker.RecordSuccess(Backup, 512 * 1024, 5.0);
        }
        CollectionAssert.AreEqual(new[] { Primary, Backup }, mixedTracker.OrderCandidates([Primary, Backup], expectedSize: 16 * 1024).ToArray());

        // 样本过期后恢复原序。
        now += 120_001;
        CollectionAssert.AreEqual(new[] { Primary, Backup }, tracker.OrderCandidates([Primary, Backup], expectedSize: 16 * 1024).ToArray());

        // bytes == 0（如限速样本）或非法耗时不得污染小文件记录。
        var zeroTracker = new DownloadSourceHealthTracker(() => now);
        for (var i = 0; i < 5; i++)
            zeroTracker.RecordSuccess(Primary, 0, 5.0, requestElapsedSeconds: 5.0);
        CollectionAssert.AreEqual(new[] { Primary, Backup }, zeroTracker.OrderCandidates([Primary, Backup], expectedSize: 16 * 1024).ToArray());
    }
}
