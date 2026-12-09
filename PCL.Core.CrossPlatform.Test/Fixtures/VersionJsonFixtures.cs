namespace PCL.Core.CrossPlatform.Test.Fixtures;

internal static class VersionJsonFixtures
{
    public const string Mojang189 = """
    {
      "id": "1.8.9",
      "type": "release",
      "mainClass": "net.minecraft.client.main.Main",
      "minecraftArguments": "--username ${auth_player_name} --version ${version_name} --gameDir ${game_directory} --assetsDir ${assets_root} --assetIndex ${assets_index_name}",
      "libraries": [
        {
          "name": "ca.weblite:java-objc-bridge:1.0.0",
          "downloads": {
            "artifact": {
              "path": "ca/weblite/java-objc-bridge/1.0.0/java-objc-bridge-1.0.0.jar",
              "sha1": "6ef160c3133a78de015830860197602ca1c855d3",
              "size": 40502,
              "url": "https://libraries.minecraft.net/ca/weblite/java-objc-bridge/1.0.0/java-objc-bridge-1.0.0.jar"
            },
            "classifiers": {
              "natives-osx": {
                "path": "ca/weblite/java-objc-bridge/1.0.0/java-objc-bridge-1.0.0-natives-osx.jar",
                "sha1": "08befab4894d55875f33c3d300f4f71e6e828f64",
                "size": 5629,
                "url": "https://libraries.minecraft.net/ca/weblite/java-objc-bridge/1.0.0/java-objc-bridge-1.0.0-natives-osx.jar"
              }
            }
          },
          "natives": {
            "osx": "natives-osx"
          },
          "rules": [
            { "action": "allow", "os": { "name": "osx" } }
          ]
        },
        {
          "name": "org.lwjgl.lwjgl:lwjgl-platform:2.9.2-nightly-20140822",
          "downloads": {
            "classifiers": {
              "natives-osx": {
                "path": "org/lwjgl/lwjgl/lwjgl-platform/2.9.2-nightly-20140822/lwjgl-platform-2.9.2-nightly-20140822-natives-osx.jar",
                "sha1": "79f5ce2fea02e77fe47a3c745219167a542121d7",
                "size": 461139,
                "url": "https://libraries.minecraft.net/org/lwjgl/lwjgl/lwjgl-platform/2.9.2-nightly-20140822/lwjgl-platform-2.9.2-nightly-20140822-natives-osx.jar"
              },
              "natives-windows": {
                "path": "org/lwjgl/lwjgl/lwjgl-platform/2.9.2-nightly-20140822/lwjgl-platform-2.9.2-nightly-20140822-natives-windows.jar",
                "sha1": "78b2a55ce4dc29c6b3ec4df8ca165eba05f9b341",
                "size": 609967,
                "url": "https://libraries.minecraft.net/org/lwjgl/lwjgl/lwjgl-platform/2.9.2-nightly-20140822/lwjgl-platform-2.9.2-nightly-20140822-natives-windows.jar"
              }
            }
          },
          "natives": {
            "osx": "natives-osx",
            "windows": "natives-windows"
          },
          "rules": [
            { "action": "allow" },
            { "action": "disallow", "os": { "name": "osx", "version": "^10\\.5\\.\\d$" } }
          ]
        },
        {
          "name": "tv.twitch:twitch-platform:6.5",
          "downloads": {
            "classifiers": {
              "natives-osx": {
                "path": "tv/twitch/twitch-platform/6.5/twitch-platform-6.5-natives-osx.jar",
                "sha1": "5f9d1eeab11177c9cf44594a7b9249983952f595",
                "size": 455359,
                "url": "https://libraries.minecraft.net/tv/twitch/twitch-platform/6.5/twitch-platform-6.5-natives-osx.jar"
              },
              "natives-windows-64": {
                "path": "tv/twitch/twitch-platform/6.5/twitch-platform-6.5-natives-windows-64.jar",
                "sha1": "9fdd0fd5aed0817063dcf95b69349a171f447ebd",
                "size": 580098,
                "url": "https://libraries.minecraft.net/tv/twitch/twitch-platform/6.5/twitch-platform-6.5-natives-windows-64.jar"
              }
            }
          },
          "natives": {
            "osx": "natives-osx",
            "windows": "natives-windows-${arch}"
          }
        }
      ]
    }
    """;

    public const string Forge1122 = """
    {
      "id": "1.12.2-forge-14.23.5.2860",
      "inheritsFrom": "1.12.2",
      "mainClass": "net.minecraft.launchwrapper.Launch",
      "minecraftArguments": "--username ${auth_player_name} --version ${version_name} --gameDir ${game_directory} --tweakClass net.minecraftforge.fml.common.launcher.FMLTweaker",
      "libraries": [
        {
          "name": "net.minecraftforge:forge:1.12.2-14.23.5.2860",
          "downloads": {
            "artifact": {
              "path": "net/minecraftforge/forge/1.12.2-14.23.5.2860/forge-1.12.2-14.23.5.2860.jar",
              "sha1": "1111111111111111111111111111111111111111",
              "size": 4300000,
              "url": "https://maven.minecraftforge.net/net/minecraftforge/forge/1.12.2-14.23.5.2860/forge-1.12.2-14.23.5.2860.jar"
            }
          }
        },
        {
          "name": "org.lwjgl.lwjgl:lwjgl-platform:2.9.4-nightly-20150209",
          "downloads": {
            "classifiers": {
              "natives-osx": {
                "path": "org/lwjgl/lwjgl/lwjgl-platform/2.9.4-nightly-20150209/lwjgl-platform-2.9.4-nightly-20150209-natives-osx.jar",
                "sha1": "bcab850f8f487c3f4c4dbabde778bb82bd1a40ed",
                "size": 426822,
                "url": "https://libraries.minecraft.net/org/lwjgl/lwjgl/lwjgl-platform/2.9.4-nightly-20150209/lwjgl-platform-2.9.4-nightly-20150209-natives-osx.jar"
              },
              "natives-linux": {
                "path": "org/lwjgl/lwjgl/lwjgl-platform/2.9.4-nightly-20150209/lwjgl-platform-2.9.4-nightly-20150209-natives-linux.jar",
                "sha1": "931074f46c795d2f7b30ed6395df5715cfd7675b",
                "size": 578680,
                "url": "https://libraries.minecraft.net/org/lwjgl/lwjgl/lwjgl-platform/2.9.4-nightly-20150209/lwjgl-platform-2.9.4-nightly-20150209-natives-linux.jar"
              }
            }
          },
          "natives": {
            "osx": "natives-osx",
            "linux": "natives-linux"
          },
          "rules": [
            { "action": "allow" },
            { "action": "disallow", "os": { "name": "osx", "version": "^10\\.5\\.\\d$" } }
          ]
        }
      ]
    }
    """;

    public const string Fabric1201 = """
    {
      "id": "fabric-loader-0.15.11-1.20.1",
      "inheritsFrom": "1.20.1",
      "mainClass": "net.fabricmc.loader.impl.launch.knot.KnotClient",
      "arguments": {
        "game": [
          "--username", "${auth_player_name}",
          "--version", "${version_name}",
          {
            "rules": [
              { "action": "allow", "features": { "is_demo_user": true } }
            ],
            "value": "--demo"
          },
          {
            "rules": [
              { "action": "allow", "features": { "has_custom_resolution": true } }
            ],
            "value": [ "--width", "${resolution_width}", "--height", "${resolution_height}" ]
          }
        ],
        "jvm": [
          {
            "rules": [
              { "action": "allow", "os": { "name": "osx" } }
            ],
            "value": [ "-XstartOnFirstThread" ]
          },
          {
            "rules": [
              { "action": "allow", "os": { "name": "windows" } }
            ],
            "value": "-XX:HeapDumpPath=MojangTricksIntelDriversForPerformance_javaw.exe_minecraft.exe.heapdump"
          },
          {
            "rules": [
              { "action": "allow", "os": { "arch": "x86" } }
            ],
            "value": "-Xss1M"
          },
          "-Djava.library.path=${natives_directory}",
          "-cp",
          "${classpath}"
        ]
      },
      "libraries": [
        {
          "name": "net.fabricmc:fabric-loader:0.15.11",
          "url": "https://maven.fabricmc.net/"
        },
        {
          "name": "org.lwjgl:lwjgl:3.3.1",
          "downloads": {
            "artifact": {
              "path": "org/lwjgl/lwjgl/3.3.1/lwjgl-3.3.1.jar",
              "sha1": "ae58664f88e18a9bb2c77b063833ca7aaec484cb",
              "size": 727710,
              "url": "https://libraries.minecraft.net/org/lwjgl/lwjgl/3.3.1/lwjgl-3.3.1.jar"
            }
          }
        },
        {
          "name": "org.lwjgl:lwjgl:3.3.1:natives-macos",
          "downloads": {
            "artifact": {
              "path": "org/lwjgl/lwjgl/3.3.1/lwjgl-3.3.1-natives-macos.jar",
              "sha1": "a903227d701be8786e9d5b1bf22bf2a9060eb6f2",
              "size": 57282,
              "url": "https://libraries.minecraft.net/org/lwjgl/lwjgl/3.3.1/lwjgl-3.3.1-natives-macos.jar"
            }
          },
          "rules": [
            { "action": "allow", "os": { "name": "osx" } }
          ]
        },
        {
          "name": "org.lwjgl:lwjgl:3.3.1:natives-macos-arm64",
          "downloads": {
            "artifact": {
              "path": "org/lwjgl/lwjgl/3.3.1/lwjgl-3.3.1-natives-macos-arm64.jar",
              "sha1": "39a763a47aa78be02c184569e5d64e78102b8e2e",
              "size": 48925,
              "url": "https://libraries.minecraft.net/org/lwjgl/lwjgl/3.3.1/lwjgl-3.3.1-natives-macos-arm64.jar"
            }
          },
          "rules": [
            { "action": "allow", "os": { "name": "osx" } }
          ]
        },
        {
          "name": "org.lwjgl:lwjgl:3.3.1:natives-windows",
          "downloads": {
            "artifact": {
              "path": "org/lwjgl/lwjgl/3.3.1/lwjgl-3.3.1-natives-windows.jar",
              "sha1": "0036c37f16ab611b3aa11f3bcf80b1d509b4ce6b",
              "size": 159361,
              "url": "https://libraries.minecraft.net/org/lwjgl/lwjgl/3.3.1/lwjgl-3.3.1-natives-windows.jar"
            }
          },
          "rules": [
            { "action": "allow", "os": { "name": "windows" } }
          ]
        },
        {
          "name": "ca.weblite:java-objc-bridge:1.1",
          "downloads": {
            "artifact": {
              "path": "ca/weblite/java-objc-bridge/1.1/java-objc-bridge-1.1.jar",
              "sha1": "1227f9e0666314f9de41477e3ec277e542ed7f7b",
              "size": 1330045,
              "url": "https://libraries.minecraft.net/ca/weblite/java-objc-bridge/1.1/java-objc-bridge-1.1.jar"
            }
          },
          "rules": [
            { "action": "allow", "os": { "name": "osx" } }
          ]
        }
      ]
    }
    """;

    public const string Mojang1214 = """
    {
      "id": "1.21.4",
      "type": "release",
      "mainClass": "net.minecraft.client.main.Main",
      "arguments": {
        "game": [
          "--username", "${auth_player_name}",
          "--version", "${version_name}",
          {
            "rules": [
              { "action": "allow", "features": { "is_quick_play_singleplayer": true } }
            ],
            "value": [ "--quickPlaySingleplayer", "${quickPlaySingleplayer}" ]
          }
        ],
        "jvm": [
          {
            "rules": [
              { "action": "allow", "os": { "name": "osx" } }
            ],
            "value": [ "-XstartOnFirstThread" ]
          },
          "-Djava.library.path=${natives_directory}",
          "-Djna.tmpdir=${natives_directory}",
          "-cp",
          "${classpath}"
        ]
      },
      "libraries": [
        {
          "name": "org.lwjgl:lwjgl:3.3.3",
          "downloads": {
            "artifact": {
              "path": "org/lwjgl/lwjgl/3.3.3/lwjgl-3.3.3.jar",
              "sha1": "2958721b5528d984f5fd18cb6bd342b2386c717a",
              "size": 768183,
              "url": "https://libraries.minecraft.net/org/lwjgl/lwjgl/3.3.3/lwjgl-3.3.3.jar"
            }
          }
        },
        {
          "name": "org.lwjgl:lwjgl:3.3.3:natives-macos",
          "downloads": {
            "artifact": {
              "path": "org/lwjgl/lwjgl/3.3.3/lwjgl-3.3.3-natives-macos.jar",
              "sha1": "8b7f5bb3b567f7b0b2fb0a756f598ef6d3545345",
              "size": 58100,
              "url": "https://libraries.minecraft.net/org/lwjgl/lwjgl/3.3.3/lwjgl-3.3.3-natives-macos.jar"
            }
          },
          "rules": [
            { "action": "allow", "os": { "name": "osx" } }
          ]
        },
        {
          "name": "org.lwjgl:lwjgl:3.3.3:natives-macos-arm64",
          "downloads": {
            "artifact": {
              "path": "org/lwjgl/lwjgl/3.3.3/lwjgl-3.3.3-natives-macos-arm64.jar",
              "sha1": "82c7d9b8f38b4f4cb96a35e9c216e11635f71677",
              "size": 49500,
              "url": "https://libraries.minecraft.net/org/lwjgl/lwjgl/3.3.3/lwjgl-3.3.3-natives-macos-arm64.jar"
            }
          },
          "rules": [
            { "action": "allow", "os": { "name": "osx" } }
          ]
        },
        {
          "name": "org.lwjgl:lwjgl:3.3.3:natives-linux",
          "downloads": {
            "artifact": {
              "path": "org/lwjgl/lwjgl/3.3.3/lwjgl-3.3.3-natives-linux.jar",
              "sha1": "6c0cb183457213be111f21f99a365bc4e046e4c1",
              "size": 124560,
              "url": "https://libraries.minecraft.net/org/lwjgl/lwjgl/3.3.3/lwjgl-3.3.3-natives-linux.jar"
            }
          },
          "rules": [
            { "action": "allow", "os": { "name": "linux" } }
          ]
        },
        {
          "name": "org.lwjgl:lwjgl-freetype:3.3.3:natives-macos-patch",
          "downloads": {
            "artifact": {
              "path": "org/lwjgl/lwjgl-freetype/3.3.3/lwjgl-freetype-3.3.3-natives-macos-patch.jar",
              "sha1": "76a5e4466c42138bc27f95715c6d8058e7e467a7",
              "size": 310200,
              "url": "https://libraries.minecraft.net/org/lwjgl/lwjgl-freetype/3.3.3/lwjgl-freetype-3.3.3-natives-macos-patch.jar"
            }
          },
          "rules": [
            { "action": "allow", "os": { "name": "osx" } }
          ]
        }
      ]
    }
    """;
}
