using System;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PCL.Core.App.Localization;
using PCL.Mac.Localization;
using PCL.Mac.Models;
using PCL.Mac.ViewModels;

namespace PCL.Mac.Test.ViewModels;

[TestClass]
[DoNotParallelize]
public class MainWindowViewModelTests
{
    [TestMethod]
    public async Task InitializeAndNavigate_ShouldLoadStateAndSwitchAllFivePages()
    {
        var backend = new FakeLauncherBackend();
        var vm = new MainWindowViewModel(backend);
        await vm.InitializeAsync();

        Assert.AreEqual(NavPage.Launch, vm.CurrentPage);
        Assert.IsTrue(vm.IsLaunchSelected);
        Assert.AreSame(vm.LaunchPage, vm.CurrentPageViewModel);

        Assert.HasCount(1, vm.LaunchPage.Accounts);
        Assert.AreEqual("1.21.4-Fabric", vm.LaunchPage.SelectedInstance?.Id);
        Assert.IsFalse(vm.LaunchPage.ShowRosettaHint);
        Assert.IsTrue(vm.LaunchPage.CanLaunch);

        vm.NavigateToCommand.Execute(NavPage.Instances);
        Assert.IsTrue(vm.IsInstancesSelected);
        Assert.AreSame(vm.InstancesPage, vm.CurrentPageViewModel);

        vm.NavigateToCommand.Execute(NavPage.Download);
        Assert.IsTrue(vm.IsDownloadSelected);
        Assert.AreSame(vm.DownloadPage, vm.CurrentPageViewModel);

        vm.NavigateToCommand.Execute(NavPage.Logs);
        Assert.IsTrue(vm.IsLogsSelected);
        Assert.AreSame(vm.LogsPage, vm.CurrentPageViewModel);

        vm.NavigateToCommand.Execute(NavPage.Settings);
        Assert.IsTrue(vm.IsSettingsSelected);
        Assert.AreSame(vm.SettingsPage, vm.CurrentPageViewModel);
    }

    [TestMethod]
    public async Task AccountsInstancesAndRosetta_ShouldInteractThroughViewModels()
    {
        var backend = new FakeLauncherBackend();
        var vm = new MainWindowViewModel(backend);
        await vm.InitializeAsync();

        vm.LaunchPage.NewOfflineUsername = "MacCrafter";
        vm.LaunchPage.AddOfflineAccountCommand.Execute(null);
        Assert.HasCount(2, vm.LaunchPage.Accounts);
        Assert.AreEqual("MacCrafter", vm.LaunchPage.SelectedAccount?.PlayerName);

        // 选择 Forge 1.12.2 应展示 Rosetta 提示并能设回启动页目标
        vm.InstancesPage.SelectedInstance = vm.InstancesPage.Instances[1];
        vm.InstancesPage.SetAsLaunchTargetCommand.Execute(null);
        Assert.AreEqual(NavPage.Launch, vm.CurrentPage);
        Assert.AreEqual("1.12.2-Forge", vm.LaunchPage.SelectedInstance?.Id);
        Assert.IsTrue(vm.LaunchPage.ShowRosettaHint);

        vm.LaunchPage.ExportShellScriptCommand.Execute(null);
        Assert.IsTrue(vm.LaunchPage.ExportedScriptHint.EndsWith(".sh", StringComparison.Ordinal));
        Assert.IsTrue(vm.LaunchPage.StatusBarText.Contains("已导出启动脚本", StringComparison.Ordinal));

        await vm.LaunchPage.LaunchCommand.ExecuteAsync(null);
        Assert.IsTrue(vm.LaunchPage.IsGameRunning);
        Assert.IsFalse(vm.LaunchPage.CanLaunch);
        vm.LaunchPage.CancelLaunchCommand.Execute(null);
        Assert.IsFalse(vm.LaunchPage.IsGameRunning);

        vm.LaunchPage.DeleteSelectedAccountCommand.Execute(null);
        Assert.HasCount(1, vm.LaunchPage.Accounts);
    }

    [TestMethod]
    public async Task DownloadLogsAndSettings_ShouldFilterAndSwitchLanguage()
    {
        var backend = new FakeLauncherBackend();
        var vm = new MainWindowViewModel(backend);
        await vm.InitializeAsync();

        try
        {
            await vm.DownloadPage.FetchManifestCommand.ExecuteAsync(null);
            Assert.HasCount(1, vm.DownloadPage.FilteredVersions);
            vm.DownloadPage.IncludeSnapshots = true;
            Assert.HasCount(2, vm.DownloadPage.FilteredVersions);
            vm.DownloadPage.VersionFilterText = "25w";
            Assert.HasCount(1, vm.DownloadPage.FilteredVersions);

            await vm.DownloadPage.FetchJdkPackagesCommand.ExecuteAsync(null);
            Assert.HasCount(1, vm.DownloadPage.JdkPackages);

            vm.LogsPage.AppendLog(new GameLogLine(DateTimeOffset.Now, GameLogLevel.Info, "Loaded 12 mods"));
            vm.LogsPage.AppendLog(new GameLogLine(DateTimeOffset.Now, GameLogLevel.Error, "LWJGL error"));
            Assert.HasCount(2, vm.LogsPage.FilteredLogs);
            vm.LogsPage.FilterKeyword = "error";
            Assert.HasCount(1, vm.LogsPage.FilteredLogs);
            vm.LogsPage.ForceKillCommand.Execute(null);
            Assert.IsTrue(backend.ForceKillCalled);
            vm.LogsPage.ClearLogsCommand.Execute(null);
            Assert.IsEmpty(vm.LogsPage.FilteredLogs);

            vm.SettingsPage.LanguageIndex = 1;
            Assert.AreEqual("en-US", LocalizationService.CurrentLanguage.Code);
            Assert.IsTrue(Loc.Instance.IsEnglish);
            Assert.AreEqual("en-US", backend.Preferences.LanguageCode);

            vm.SettingsPage.ManualJavaPath = "/opt/homebrew/opt/openjdk@21/libexec/openjdk.jdk/Contents/Home/bin/java";
            vm.SettingsPage.AddManualJavaCommand.Execute(null);
            Assert.AreEqual("/opt/homebrew/opt/openjdk@21/libexec/openjdk.jdk/Contents/Home/bin/java",
                vm.LaunchPage.SelectedJava?.ExecutablePath);
        }
        finally
        {
            LocalizationService.Apply("zh-CN", save: false);
            Loc.Instance.Refresh();
        }
    }
}
