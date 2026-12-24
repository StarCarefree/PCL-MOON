using Microsoft.VisualStudio.TestTools.UnitTesting;
using PCL.Core.Minecraft.Launcher;

namespace PCL.Core.Test.Minecraft;

[TestClass]
public sealed class StartupAccelerationPolicyTest
{
    [TestMethod]
    [DataRow(21, true, "", true)]
    [DataRow(21, true, "-Xmx4G", true)]
    [DataRow(17, true, "-Xmx4G", true)]
    [DataRow(8, true, "-Xmx4G", false)]
    [DataRow(21, false, "-Xmx4G", false)]
    [DataRow(21, true, "-Dpclmoon.startup.disabled=true", false)]
    [DataRow(17, true, "-Dpclmoon.startup.disabled=true", false)]
    [DataRow(21, true, "-Dmooncl.startup.disabled=true", false)]
    [DataRow(21, true, "@options.txt", false)]
    [DataRow(21, true, "-XX:Flags=options.txt", false)]
    [DataRow(21, true, "\"unclosed", false)]
    [DataRow(21, true, "-javaagent:pcl-moon-startup-agent.jar", false)]
    [DataRow(21, true, "-Dpclmoon.startup.enabled=true", true)]
    [DataRow(21, true, "-Dpclmoon.startup.enabled=TRUE", true)]
    [DataRow(21, true, "\"-Dpclmoon.startup.enabled=true\"", true)]
    [DataRow(21, true, "-Dpclmoon.startup.enabled=\"true\"", true)]
    [DataRow(17, true, "-Dpclmoon.startup.enabled=true", true)]
    [DataRow(17, true, "-Dpclmoon.startup.enabled=true -Dpclmoon.startup.disabled=true", false)]
    [DataRow(17, false, "-Dpclmoon.startup.enabled=true", false)]
    [DataRow(17, true, "-Dpclmoon.startup.enabled=true @options.txt", false)]
    [DataRow(8, true, "-Dpclmoon.startup.enabled=true", false)]
    [DataRow(18, true, "-Dpclmoon.startup.enabled=true", false)]
    [DataRow(25, true, "-Dpclmoon.startup.enabled=true", false)]
    [DataRow(21, false, "-Dpclmoon.startup.enabled=true", false)]
    [DataRow(21, true, "-Dpclmoon.startup.enabled=false", false)]
    [DataRow(21, true, "-Dpclmoon.startup.enabled=true -Dpclmoon.startup.enabled=false", false)]
    [DataRow(21, true, "-Dpclmoon.startup.enabled=false -Dpclmoon.startup.enabled=true", true)]
    [DataRow(21, true, "-Dpclmoon.startup.enabled=true -Dpclmoon.startup.disabled=true", false)]
    [DataRow(21, true, "-Dpclmoon.startup.enabled=true -Dpclmoon.startup.disabled=TRUE", false)]
    [DataRow(21, true, "-Dpclmoon.startup.enabled=true -Dpclmoon.startup.disabled=true -Dpclmoon.startup.disabled=false", true)]
    [DataRow(21, true, "-Dnote=\"example -Dpclmoon.startup.enabled=false\"", true)]
    [DataRow(21, true, "-Dnote=\"example -Dpclmoon.startup.disabled=true\"", true)]
    [DataRow(21, true, "-Dpclmoon.startup.enabled=true @options.txt", false)]
    [DataRow(21, true, "-Dpclmoon.startup.enabled=true -XX:Flags=options.txt", false)]
    [DataRow(21, true, "-Dpclmoon.startup.enabled=true \"unclosed", false)]
    [DataRow(21, true, "-Dpclmoon.startup.enabled=true -javaagent:\"C:/a b/pcl-moon-startup-agent-hash.jar\"", false)]
    [DataRow(21, true, "-Dmooncl.startup.enabled=true", true)]
    [DataRow(21, true, "-Dmooncl.startup.enabled=TRUE", true)]
    [DataRow(21, true, "\"-Dmooncl.startup.enabled=true\"", true)]
    [DataRow(21, true, "-Dmooncl.startup.enabled=true -Dmooncl.startup.disabled=true", false)]
    [DataRow(21, true, "-Dmooncl.startup.enabled=true -Dpclmoon.startup.disabled=true", false)]
    [DataRow(21, true, "-Dpclmoon.startup.enabled=true -Dmooncl.startup.disabled=true", false)]
    [DataRow(21, true, "-Dmooncl.startup.enabled=false", false)]
    [DataRow(21, true, "-Dmooncl.startup.enabled=true -javaagent:\"C:/a b/mooncl-startup-agent-hash.jar\"", false)]
    [DataRow(21, true, "-Dpclmoon.startup.enabled=true -javaagent:\"C:/a b/mooncl-startup-agent-hash.jar\"", false)]
    public void DefaultsOnWithCompatibilityAndExplicitOverrides(int java, bool is64Bit, string arguments, bool expected)
    {
        Assert.AreEqual(expected, StartupAccelerationPolicy.ShouldInject(java, is64Bit, arguments, hasForge: true));
    }

    [TestMethod]
    [DataRow(17, false, false)]
    [DataRow(17, true, true)]
    [DataRow(21, false, true)]
    [DataRow(21, true, true)]
    public void Java17RequiresForge(int java, bool hasForge, bool expected)
    {
        Assert.AreEqual(expected, StartupAccelerationPolicy.ShouldInject(java, true,
            "-Xmx4G", hasForge));
    }

    [TestMethod]
    [DataRow(21, "-Xshare:dump -Xmx4G", false)]
    [DataRow(21, "-XX:SharedArchiveFile=app.jsa -Xmx4G", false)]
    [DataRow(21, "-XX:SharedArchiveFile=\"C:/a b/app.jsa\" -Xmx4G", false)]
    [DataRow(21, "-XX:ArchiveClassesAtExit=app.jsa -Xmx4G", false)]
    [DataRow(21, "-XX:+AutoCreateSharedArchive -Xmx4G", false)]
    [DataRow(21, "-XX:+DumpSharedSpaces -Xmx4G", false)]
    [DataRow(21, "-XX:+AutoCreateSharedArchive -XX:SharedArchiveFile=app.jsa -XX:+AllowArchivingWithJavaAgent", true)]
    [DataRow(21, "-XX:+AutoCreateSharedArchive -XX:+AllowArchivingWithJavaAgent -XX:-AllowArchivingWithJavaAgent", false)]
    [DataRow(21, "-Dnote=\"-XX:+AutoCreateSharedArchive\"", true)]
    public void CdsConflictBlocksInjectionUnlessExplicitlyAllowed(int java, string arguments, bool expected)
    {
        Assert.AreEqual(expected, StartupAccelerationPolicy.ShouldInject(java, true, arguments, hasForge: true));
    }

    [TestMethod]
    [DataRow(17, true, false, "-Xmx4G", true, "")]
    [DataRow(17, false, true, "-Xmx4G", false, "")]
    [DataRow(21, false, true, "-Xmx4G", true, "")]
    [DataRow(21, true, true, "-Xmx4G", true, "")]
    [DataRow(21, true, false, "-Xmx4G", true, "-Dpclmoon.startup.jdkLookup.disabled=true")]
    [DataRow(21, true, false, "-Dpclmoon.startup.jdkLookup.disabled=false", true, "")]
    [DataRow(21, false, false, "-Xmx4G", true, "-Dpclmoon.startup.jdkLookup.disabled=true -Dpclmoon.startup.forgeFastRead.disabled=true")]
    [DataRow(21, false, false, "-Dpclmoon.startup.jdkLookup.disabled=false", true, "-Dpclmoon.startup.forgeFastRead.disabled=true")]
    [DataRow(21, false, false, "-Dpclmoon.startup.forgeFastRead.disabled=false", true, "-Dpclmoon.startup.jdkLookup.disabled=true")]
    [DataRow(21, false, false, "-Dpclmoon.startup.jdkLookup.disabled=false -Dpclmoon.startup.forgeFastRead.disabled=false", true, "")]
    public void EvaluateRoutesArgumentsByJavaAndLoader(
        int java, bool hasForgeLike, bool hasFabricLike, string arguments,
        bool expectedInject, string expectedExtra)
    {
        var decision = StartupAccelerationPolicy.Evaluate(java, true, arguments, hasForgeLike, hasFabricLike);
        Assert.AreEqual(expectedInject, decision.ShouldInject);
        Assert.AreEqual(expectedExtra, decision.ExtraJvmArguments);
    }
}
