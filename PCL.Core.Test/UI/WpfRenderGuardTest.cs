using System;
using System.Runtime.InteropServices;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PCL.Core.UI;

namespace PCL.Core.Test.UI;

[TestClass]
public class WpfRenderGuardTest
{
    [TestMethod]
    public void IsRenderThreadFailure_ShouldDetectDirectAndWrappedExceptions()
    {
        var direct = new COMException("UCEERR_RENDERTHREADFAILURE (0x88980406)", WpfRenderGuard.UceErrRenderThreadFailure);
        Assert.IsTrue(WpfRenderGuard.IsRenderThreadFailure(direct));

        var wrapped = new InvalidOperationException("wrapper", direct);
        Assert.IsTrue(WpfRenderGuard.IsRenderThreadFailure(wrapped));

        var aggregate = new AggregateException(new InvalidOperationException("other"), direct);
        Assert.IsTrue(WpfRenderGuard.IsRenderThreadFailure(aggregate));

        var messageOnly = new InvalidOperationException("Failure: UCEERR_RENDERTHREADFAILURE");
        Assert.IsTrue(WpfRenderGuard.IsRenderThreadFailure(messageOnly));
    }

    [TestMethod]
    public void IsRenderThreadFailure_ShouldIgnoreNullAndUnrelatedExceptions()
    {
        Assert.IsFalse(WpfRenderGuard.IsRenderThreadFailure(null));
        Assert.IsFalse(WpfRenderGuard.IsRenderThreadFailure(new InvalidOperationException("normal error")));

        // 0x88982F50 是 WINCODEC_ERR_COMPONENTNOTFOUND，不能误判为渲染线程崩溃
        var wicError = new COMException("无法找不到组件。", unchecked((int)0x88982F50));
        Assert.IsFalse(WpfRenderGuard.IsRenderThreadFailure(wicError));
    }

    [TestMethod]
    public void IsSoftwareRenderForced_ShouldMatchCaseInsensitiveArgument()
    {
        Assert.IsFalse(WpfRenderGuard.IsSoftwareRenderForced([]));
        Assert.IsFalse(WpfRenderGuard.IsSoftwareRenderForced(["--console", "--debug"]));
        Assert.IsTrue(WpfRenderGuard.IsSoftwareRenderForced(["--software-render"]));
        Assert.IsTrue(WpfRenderGuard.IsSoftwareRenderForced(["--CONSOLE", "--SOFTWARE-RENDER"]));
    }

    [TestMethod]
    public void ShouldOfferSoftwareRenderRestart_ShouldAvoidRestartLoopInSoftwareMode()
    {
        var renderError = new COMException("UCEERR_RENDERTHREADFAILURE", WpfRenderGuard.UceErrRenderThreadFailure);

        Assert.IsTrue(WpfRenderGuard.ShouldOfferSoftwareRenderRestart(renderError, isSoftwareRenderActive: false));
        Assert.IsFalse(WpfRenderGuard.ShouldOfferSoftwareRenderRestart(renderError, isSoftwareRenderActive: true));
        Assert.IsFalse(WpfRenderGuard.ShouldOfferSoftwareRenderRestart(new InvalidOperationException("other"), isSoftwareRenderActive: false));
    }
}
