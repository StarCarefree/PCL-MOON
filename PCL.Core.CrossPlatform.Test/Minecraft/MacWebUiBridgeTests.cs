using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PCL.Core.CrossPlatform.Test.Fixtures;
using PCL.Core.Minecraft.CrossPlatform;

namespace PCL.Core.CrossPlatform.Test.Minecraft;

[TestClass]
public class MacWebUiBridgeTests
{
    [TestMethod]
    public async Task HandleMessageAsync_StatusBootstrapLauncherNativeAndExternal_ShouldFollowProtocol()
    {
        var instances = new[]
        {
            new McInstanceInfo(
                Id: "1.21.4-Fabric",
                MinecraftVersion: "1.21.4",
                LoaderType: McModLoaderType.Fabric,
                LoaderVersion: "0.16.10",
                MainClass: "net.fabricmc.loader.impl.launch.knot.KnotClient",
                RequiredJavaMajorVersion: 21,
                VersionDirectory: "/mc/versions/1.21.4-Fabric",
                JsonPath: "/mc/versions/1.21.4-Fabric/1.21.4-Fabric.json",
                ClientJarPath: "/mc/versions/1.21.4-Fabric/1.21.4-Fabric.jar",
                GameDirectory: "/mc",
                LibrariesDirectory: "/mc/libraries",
                AssetsDirectory: "/mc/assets",
                InheritsFrom: "1.21.4",
                ReleaseTime: DateTimeOffset.UtcNow,
                NativeSummary: new McInstanceNativeSummary(10, 8, 2, McPlatformTarget.MacOsArm64(), false))
        };

        using var bridge = new MacWebUiBridge(new MacWebUiBridgeOptions
        {
            MinecraftDirectory = "/mc",
            InitialInstances = instances,
            InitialAccount = new McLauncherAccount("offline:1", McAccountType.Offline, "Tester", "00112233445566778899aabbccddeeff"),
            Language = "zh",
            Version = "2.18.0",
            Branch = "macOS"
        });

        var downlink = new List<string>();
        string? navPage = null;
        string? externalUrl = null;
        string? launcherAction = null;
        bridge.DownlinkMessageReady += (_, msg) => downlink.Add(msg);
        bridge.NativeNavigationRequested += (_, page) => navPage = page;
        bridge.ExternalUrlRequested += (_, url) => externalUrl = url;
        bridge.LauncherActionRequested += (_, op) => launcherAction = op;

        var statusReplies = await bridge.HandleMessageAsync("""{"type":"status"}""");
        Assert.HasCount(1, statusReplies);
        var statusObj = JsonNode.Parse(statusReplies[0])!.AsObject();
        Assert.AreEqual("status", statusObj["type"]?.GetValue<string>());
        Assert.IsTrue(statusObj["presented"]?.GetValue<bool>());

        var bootReplies = await bridge.HandleMessageAsync("""{"type":"bootstrap"}""");
        Assert.HasCount(2, bootReplies);
        Assert.AreEqual("bootstrap", JsonNode.Parse(bootReplies[0])!["type"]?.GetValue<string>());
        var browseObj = JsonNode.Parse(bootReplies[1])!.AsObject();
        Assert.AreEqual("browse", browseObj["type"]?.GetValue<string>());
        Assert.AreEqual("1.21.4-Fabric", browseObj["launcher"]?["instances"]?[0]?["name"]?.GetValue<string>());
        Assert.AreEqual("Tester", browseObj["launcher"]?["account"]?["name"]?.GetValue<string>());

        var selectReplies = await bridge.HandleMessageAsync("""{"type":"launcher","operation":"select","id":"instance:1.21.4-Fabric"}""");
        Assert.HasCount(1, selectReplies);
        Assert.AreEqual("instance:1.21.4-Fabric", bridge.SelectedId);

        await bridge.HandleMessageAsync("""{"type":"launcher","operation":"openFolder"}""");
        Assert.AreEqual("openFolder", launcherAction);

        await bridge.HandleMessageAsync("""{"type":"native","page":"settings"}""");
        Assert.AreEqual("settings", navPage);

        // 只允许 http/https 外链，拒绝 file://
        await bridge.HandleMessageAsync("""{"type":"openExternal","url":"file:///etc/passwd"}""");
        Assert.IsNull(externalUrl);
        await bridge.HandleMessageAsync("""{"type":"openExternal","url":"https://modrinth.com"}""");
        Assert.AreEqual("https://modrinth.com/", externalUrl);

        var badReplies = await bridge.HandleMessageAsync("{not-json");
        Assert.AreEqual("error", JsonNode.Parse(badReplies[0])!["type"]?.GetValue<string>());
        Assert.IsNotEmpty(downlink);
    }

    [TestMethod]
    public async Task HandleMessageAsync_PlatformListDetailAndError_ShouldEchoRequestId()
    {
        var mockModrinthSearch = """
        {
          "total_hits": 1,
          "hits": [
            {
              "project_id": "AANobbMI",
              "project_type": "modpack",
              "slug": "sodium-pack",
              "title": "Sodium Pack",
              "description": "Modern rendering engine",
              "author": "jellysquid3",
              "downloads": 50000000,
              "categories": ["optimization"],
              "versions": ["1.21.4"],
              "icon_url": "https://cdn.modrinth.com/icon.png",
              "date_modified": "2025-01-01T00:00:00Z"
            }
          ]
        }
        """;

        var mockHandler = new MockHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK));
        using var httpClient = new HttpClient(mockHandler);
        using var bridge = new MacWebUiBridge(new MacWebUiBridgeOptions
        {
            HttpClient = httpClient,
            PlatformFetcher = (uri, _) =>
            {
                if (uri.Host == "api.modrinth.com" && uri.AbsolutePath.Contains("/search"))
                    return Task.FromResult(mockModrinthSearch);
                if (uri.Host == "api.modrinth.com" && uri.AbsolutePath.Contains("/project/AANobbMI"))
                    return Task.FromResult("""
                    {
                      "id": "AANobbMI",
                      "project_type": "modpack",
                      "slug": "sodium-pack",
                      "title": "Sodium Pack",
                      "description": "Modern rendering engine",
                      "body": "Full pack description",
                      "downloads": 50000000,
                      "categories": ["optimization"],
                      "game_versions": ["1.21.4"]
                    }
                    """);
                throw new InvalidOperationException("Unsupported host");
            }
        });

        var replies = await bridge.HandleMessageAsync("""
        {
          "type": "platform",
          "operation": "list",
          "source": "modrinth",
          "resourceType": "modpack",
          "requestId": "req-42",
          "page": 1,
          "query": "sodium"
        }
        """);

        Assert.HasCount(1, replies);
        var replyObj = JsonNode.Parse(replies[0])!.AsObject();
        Assert.AreEqual("platformList", replyObj["type"]?.GetValue<string>(), replyObj.ToJsonString());
        Assert.AreEqual("req-42", replyObj["requestId"]?.GetValue<string>());
        Assert.AreEqual("modrinth", replyObj["source"]?.GetValue<string>());
        Assert.AreEqual("Sodium Pack", replyObj["items"]?[0]?["name"]?.GetValue<string>());

        var detailReplies = await bridge.HandleMessageAsync("""
        {
          "type": "platform",
          "operation": "detail",
          "source": "modrinth",
          "resourceType": "modpack",
          "requestId": "req-43",
          "id": "AANobbMI"
        }
        """);
        var detailObj = JsonNode.Parse(detailReplies[0])!.AsObject();
        Assert.AreEqual("platformDetail", detailObj["type"]?.GetValue<string>(), detailObj.ToJsonString());
        Assert.AreEqual("req-43", detailObj["requestId"]?.GetValue<string>());
        Assert.AreEqual("Sodium Pack", detailObj["item"]?["name"]?.GetValue<string>());

        var errReplies = await bridge.HandleMessageAsync("""
        {
          "type": "platform",
          "operation": "list",
          "source": "unknown-source",
          "requestId": "req-99"
        }
        """);
        var errObj = JsonNode.Parse(errReplies[0])!.AsObject();
        Assert.AreEqual("platformError", errObj["type"]?.GetValue<string>());
        Assert.AreEqual("req-99", errObj["requestId"]?.GetValue<string>());
    }
}
