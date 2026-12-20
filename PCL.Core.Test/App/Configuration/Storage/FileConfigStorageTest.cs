using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PCL.Core.App.Configuration.Storage;

namespace PCL.Core.Test.App.Configuration.Storage;

[TestClass]
public class FileConfigStorageTest
{
    [TestMethod]
    public void Stop_ShouldPersistQueuedWrite()
    {
        var provider = new TestFileProvider();
        var storage = new FileConfigStorage(provider);

        storage.SetValue("JvmArgs", "-Xmx2G");
        storage.Stop();

        Assert.AreEqual("-Xmx2G", provider.Get<string>("JvmArgs"));
    }

    [TestMethod]
    public async Task CommonFileProviderSync_ShouldRetryOnTransientLockAndLeaveNoTmp()
    {
        var dir = Path.Combine(Path.GetTempPath(), "pcl_cfg_retry_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "config.txt");
        try
        {
            File.WriteAllText(path, "old", Encoding.UTF8);
            var provider = new SimpleTextProvider(path, "new");

            // 模拟短时间独占锁，验证 Sync 退避重试能够成功替换。
            using var locker = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            var releaseTask = Task.Run(async () =>
            {
                await Task.Delay(50);
                locker.Dispose();
            });

            provider.Sync();
            await releaseTask;

            Assert.AreEqual("new", File.ReadAllText(path, Encoding.UTF8));
            Assert.AreEqual(0, Directory.GetFiles(dir, "*.tmp*").Length);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    private sealed class SimpleTextProvider(string path, string content) : CommonFileProvider(path)
    {
        public override T Get<T>(string key) => throw new NotSupportedException();
        public override void Set<T>(string key, T value) => throw new NotSupportedException();
        public override bool Exists(string key) => false;
        public override void Remove(string key) => throw new NotSupportedException();

        protected override void WriteToStream(Stream stream)
        {
            var bytes = Encoding.UTF8.GetBytes(content);
            stream.Write(bytes, 0, bytes.Length);
        }
    }

    private sealed class TestFileProvider : IKeyValueFileProvider
    {
        private readonly Dictionary<string, object?> _values = [];

        public string FilePath => "test://config";

        public T Get<T>(string key) => (T)_values[key]!;

        public void Set<T>(string key, T value) => _values[key] = value;

        public bool Exists(string key) => _values.ContainsKey(key);

        public void Remove(string key) => _values.Remove(key);

        public void Sync() { }
    }
}
