jkcnsl

## Overview

jkcnsl is an unofficial command-line tool mainly intended for retrieving comments from Niconico Jikkyo.

## Disclaimer

This is an unofficial tool. Changes to Niconico Jikkyo (specific channels on https://live.nicovideo.jp/) or other factors may cause failures or other disadvantages.

The source code is provided as-is. Please inspect and build it at your own responsibility.

## Building and usage

Build it on a machine with the .NET 10 SDK installed by running `x64build.bat`. `jkcnsl` and `JkcnslLoginWindow.exe` are produced in the `publish` folders under `bin`.

Windows 10 or later is expected to be supported. `JkcnslLoginWindow.exe` can be ignored if you do not need to sign in.

On Linux, build it as follows (Ubuntu 24.04 example). The default location for the configuration file and related data is `/var/local/jkcnsl`.

> sudo apt install dotnet-sdk-10.0
> dotnet publish jkcnsl.csproj -c Release -r linux-x64 --self-contained true -p:PublishSingleFile=true -p:PublishTrimmed=true
> sudo install ./bin/Release/net10.0/linux-x64/publish/jkcnsl /usr/local/bin
> sudo mkdir /var/local/jkcnsl
> sudo chown $USER /var/local/jkcnsl  # Adjust permissions as appropriate.

A Windows build targeting `linux-x64` should also run on Linux. Use `linux-arm64` for ARM systems.

Start jkcnsl and enter a command such as:

> Lch???<Enter> (replace `???` with the Jikkyo channel number)

Comments retrieved from Niconico Jikkyo will then be printed. Enter `c<Enter>` or `q<Enter>` to exit.

To connect to a volunteer-operated refuge server, use:

> R1 wss://{volunteer viewing-session address}<Enter>

### Settings

WebSocket connections try resolved addresses at 250 ms intervals (or immediately after the previous attempt fails), alternating IPv6 and IPv4 while preserving the first address family's DNS preference. The first successful TCP connection is used and the remaining attempts are canceled. This avoids waiting for an unreachable IPv6 address before trying IPv4. The existing `web_socket_timeout_sec` still limits the entire connection operation, including DNS, TLS and the WebSocket handshake. Proxy selection and TLS certificate validation remain handled by .NET.

jkcnsl saves a few settings, such as timeouts, to `jkcnsl.json`. Enter `S<Enter>` to print all current settings. Change a setting with, for example:

> Shttp_get_timeout_sec 10<Enter>

To reset a setting to its default, enter its name without a value:

> Shttp_get_timeout_sec<Enter>

### Signing in to Niconico Jikkyo

Use `JkcnslLoginWindow.exe` to sign in. It is a GUI application that opens a dedicated Edge (WebView2) browser and saves the `nicovideo_cookie` setting (and optionally `useragent`) of the jkcnsl located in the same folder. It can also copy the cookie when jkcnsl is not present.

The basic flow is to start `JkcnslLoginWindow.exe`, sign in or out in its browser, and press the "jkcnslに保存" (save to jkcnsl) button. Some startup options adjust its behavior; see the top of `JkcnslLoginWindow/App.xaml.cs` for details.

To discard the saved login cookie from jkcnsl, enter:

> Snicovideo_cookie<Enter>

## Command-line options

  -d {directory}     Specifies where `jkcnsl.json` is read and written.
                     If omitted, the directory containing `jkcnsl.exe` is used.
                     Specify a separate directory for each user when multiple
                     users use their own accounts.
  -c {command}       One-shot command mode. Runs the specified command and exits.
  -n {pipe name}     Receives input through a named pipe instead of standard input.
  -i                 Outputs the Jikkyo stream intermittently.
  -p {PID}           Monitors the specified process and exits when it terminates
                     (for NicoJK).
  --post-as-anon     Posts comments anonymously.
  --post-drop-dup    Rejects a comment identical to the immediately previous post.
  --post-interval {msec}
                     Minimum interval in milliseconds between consecutive posts.
  --post-maxlen {len}
                     Maximum allowed length of a posted comment.

## License

MIT.

## Source

https://github.com/xtne6f/jkcnsl

Trace output is suppressed outside Windows. Build with `-p:AdditionalConstants=DO_NOT_SUPPRESS_TRACE` to disable that suppression.

Run the WebSocket connection regression tests with:

> dotnet run --project tests/HappyEyeballs/HappyEyeballs.Tests.csproj -c Release

Run local CLI integration tests (Python 3, no third-party packages or real credentials):

> python tests/Integration/test_cli.py

The files under the `dwango` and `google` directories were generated with protogen 3.2.52 from the `.proto` files in:

https://github.com/n-air-app/nicolive-comment-protobuf/tree/871fe37c088af7e34fffd93aa7c2c309be5d90d2
https://github.com/protocolbuffers/protobuf/tree/35cd01f9fe9afbeea38cc7b979a3b6bfcde82c03

using the following PowerShell commands:

> ls dwango\nicolive\chat\data\*.proto, dwango\nicolive\chat\data\atoms\*.proto, dwango\nicolive\chat\service\edge\payload.proto | Resolve-Path -Relative | %{ protogen --csharp_out=. +names=original "$_" }
> ls google\protobuf\struct.proto | Resolve-Path -Relative | %{ protogen --csharp_out=. +names=original "$_" }

## Acknowledgements

The implementation was especially informed by https://github.com/tsukumijima/TVRemotePlus and https://github.com/asannou/namami. In particular, many variable names and implementation ideas were borrowed from TVRemotePlus.

Support for the post-2024 Niconico Jikkyo system was especially informed by https://github.com/tsukumijima/NDGRClient and https://github.com/noriokun4649/TVTComment.

## Connecting through a cache server (custom addition)

When `cache_server_url` is configured, connections to Niconico Jikkyo made by the `L` command are routed through a cache server. When multiple clients watch the same channel, the cache server consolidates their upstream connections and distributes comments to them.

To configure the cache server URL:

> Scache_server_url wss://{cache server address}<Enter>

To clear the setting and return to direct Niconico Jikkyo connections:

> Scache_server_url<Enter>

When `cache_server_url` is set, `Lch???` connects to `/watch/ch???` on the cache server. When it is not set, jkcnsl connects directly to Niconico Jikkyo as before.

The `R` command for refuge servers such as NX-Jikkyo does not require a jkcnsl modification to use the cache server. Specify the destination as follows:

> R1 wss://{cache server address}/watch/{channel name}<Enter>

For NicoJK, change `refugeUri` in `NicoJK.ini` to:

> refugeUri=wss://{cache server address}/watch/{jkID}

When `refugeMixing=1` is configured in `NicoJK.ini`, setting `cache_server_url` routes both the refuge server and Niconico Jikkyo through the cache server. Duplicate Niconico Jikkyo comments forwarded from the refuge server are removed automatically.

For configuration-file placement and the `jkcnsl.json` format, see `setting/readme.txt`.

### 5ch comments from the cache server

The cache server can also deliver comments from 5ch live-commentary threads for a channel, using the source name `jk{ID}n` (for example `jk1n` for NHK General). It is delivered like a refuge server, so no jkcnsl modification is required. 5ch must be enabled on the cache server for that channel.

To view only the 5ch comments:

> R1 wss://{cache server address}/watch/jk1n<Enter>

For NicoJK, to show Niconico Jikkyo and 5ch comments together, add `n` after `{jkID}` in `refugeUri` and enable mixing in `NicoJK.ini`:

> refugeUri=wss://{cache server address}/watch/{jkID}n
> refugeMixing=1

Notes:

- 5ch comments are read-only. Posts sent to a 5ch source are rejected by the cache server.
- NicoJK mixes only one refuge source, so 5ch replaces any other refuge server (such as NX-Jikkyo) in this setup. To keep both, use the merged source below.
- The cache server adds extra fields for its web client, such as a 5ch thread identifier on each comment and a separate thread-list message. jkcnsl ignores them.

### Refuge and 5ch together from the cache server

The cache server also offers a merged source, `jk{ID}m` (for example `jk1m`), that delivers the refuge server's comments (`jk{ID}r`, such as NX-Jikkyo) and the 5ch comments (`jk{ID}n`) as one stream. It is delivered like a refuge server, so no jkcnsl modification is required. It is available for a channel when both its refuge source and its 5ch source are configured on the cache server.

To view the refuge and 5ch comments together:

> R1 wss://{cache server address}/watch/jk1m<Enter>

For NicoJK, to show Niconico Jikkyo, the refuge server and 5ch together, add `m` after `{jkID}` in `refugeUri` and enable mixing in `NicoJK.ini`:

> refugeUri=wss://{cache server address}/watch/{jkID}m
> refugeMixing=1

Notes:

- Niconico Jikkyo itself is not included in `jk{ID}m`, because NicoJK already receives it directly. Comments the refuge server forwards from Niconico Jikkyo are still recognised as forwarded, so duplicates are removed as usual.
- Posts go to the refuge server. 5ch remains read-only.
- Comment numbers (`no`) are renumbered by the cache server so the two sources do not collide.
