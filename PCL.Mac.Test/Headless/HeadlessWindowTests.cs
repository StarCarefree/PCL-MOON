using System.Threading.Tasks;
using Avalonia.Threading;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PCL.Core.App.Localization;
using PCL.Mac.Localization;
using PCL.Mac.Models;
using PCL.Mac.ViewModels;
using PCL.Mac.Views;

namespace PCL.Mac.Test.Headless;

[TestClass]
[DoNotParallelize]
public class HeadlessWindowTests
{
    [TestMethod]
    public Task MainWindow_HeadlessRenderAndNavigation_ShouldInitializeWithoutErrors()
    {
        return HeadlessSessionFixture.RunOnUiAsync(() =>
        {
            var backend = new FakeLauncherBackend();
            var vm = new MainWindowViewModel(backend);
            vm.PopulateSmokeDemoState();

            var window = new MainWindow { DataContext = vm };
            window.Show();
            try
            {
                Assert.AreEqual(1120d, window.Width);
                Assert.AreEqual(700d, window.Height);
                Assert.IsTrue(window.IsVisible);

                foreach (var page in new[]
                         {
                             NavPage.Launch,
                             NavPage.Instances,
                             NavPage.Discover,
                             NavPage.Download,
                             NavPage.Logs,
                             NavPage.Settings
                         })
                {
                    vm.NavigateTo(page);
                    Dispatcher.UIThread.RunJobs();
                    Assert.AreEqual(page, vm.CurrentPage);
                }

                // 在无头窗口下切换语言应安全刷新 Loc 绑定而不抛异常
                vm.SettingsPage.LanguageIndex = 1;
                Dispatcher.UIThread.RunJobs();
                Assert.IsTrue(Loc.Instance.IsEnglish);

                vm.SettingsPage.LanguageIndex = 0;
                Dispatcher.UIThread.RunJobs();
                Assert.IsFalse(Loc.Instance.IsEnglish);
            }
            finally
            {
                LocalizationService.Apply("zh-CN", save: false);
                Loc.Instance.Refresh();
                window.Close();
            }
        });
    }
}
