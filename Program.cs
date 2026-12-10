using dwango.nicolive.chat.service.edge;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web;

namespace jkcnsl
{
    class Program
    {
        const string UnixDefaultBaseDirectory = "/var/local/jkcnsl";
        const string UserAgent = "Mozilla/5.0";
        const int MaxAcceptableWebSocketPayloadSize = 32768;
        const int MaxAcceptableProtoBufChunkSize = 1048576;
        const int HttpGetTimeoutSec = 8;
        const int WebSocketTimeoutSec = 15;
        // 終了ハンドシェイクでサーバの終了フレームを待つ時間
        const int WebSocketCloseWaitSec = 2;
        const int MixedStreamReconnectionSec = 20;

        static readonly HttpMessageInvoker WebSocketInvoker = HappyEyeballsConnector.CreateInvoker();

        // HttpClientは使いまわす。クッキーは共有しない
        static HttpClient _httpClientInstance;
        static HttpClient HttpClientInstance
        {
            get
            {
                if (_httpClientInstance == null)
                {
                    _httpClientInstance = new HttpClient(new HttpClientHandler
                    {
                        AutomaticDecompression = DecompressionMethods.All,
                        UseCookies = false
                    }) { Timeout = Timeout.InfiniteTimeSpan };
                }
                return _httpClientInstance;
            }
        }

        // .nicovideo.jpのメッセージサーバ専用
        static HttpClient _nicovideoClientInstance;
        static HttpClient NicovideoClientInstance
        {
            get
            {
                if (_nicovideoClientInstance == null)
                {
                    _nicovideoClientInstance = new HttpClient(new HttpClientHandler
                    {
                        AutomaticDecompression = DecompressionMethods.All,
                        UseCookies = false
                    });
                }
                return _nicovideoClientInstance;
            }
        }

        static readonly BlockingCollection<string> ResponseLines = new BlockingCollection<string>();

        static bool _postAsAnonymous = false;
        static bool _postDropDuplicate = false;
        static int _postIntervalMsec = 0;
        static int _postMaxlen = 0;
        static readonly object _lastPostLock = new object();
        static string _lastPostComment = "";
        static long? _lastPostTick = null;

        static int TryAcquirePostRateLimit(string text)
        {
            lock (_lastPostLock)
            {
                long now = Environment.TickCount64;
                if (_lastPostTick.HasValue && (now - _lastPostTick.Value) < _postIntervalMsec)
                {
                    // コメントはブロックされている(投稿間隔が短すぎる)
                    return 5;
                }
                if (_postMaxlen > 0 && text.Length > _postMaxlen)
                {
                    // コメント内容が長すぎる
                    return 8;
                }
                if (_postDropDuplicate && text == _lastPostComment)
                {
                    // コメントはブロックされている(投稿コメントが前回と同じ)
                    return 5;
                }
                _lastPostComment = text;
                _lastPostTick = now;
                return 0;
            }
        }

        class StreamMixingInfo
        {
            readonly object _lock = new object();
            public bool dropForwardedChat;
            public bool ignoreUnspecifiedDestinationPost;
            TimeSpan _nicovideoServerUnixTime = TimeSpan.Zero;
            long _nicovideoServerUnixTimeTick;
            TimeSpan _refugeServerUnixTime = TimeSpan.Zero;
            long _refugeServerUnixTimeTick;

            public void SetNicovideoServerTime(TimeSpan time, long tick)
            {
                lock (_lock)
                {
                    _nicovideoServerUnixTime = time;
                    _nicovideoServerUnixTimeTick = tick;
                }
            }

            public void SetRefugeServerTime(TimeSpan time, long tick)
            {
                lock (_lock)
                {
                    _refugeServerUnixTime = time;
                    _refugeServerUnixTimeTick = tick;
                }
            }

            public bool TryGetMixedTimestamp(bool isNicovideoSide, out TimeSpan at)
            {
                lock (_lock)
                {
                    if (_nicovideoServerUnixTime > TimeSpan.Zero && (!isNicovideoSide || _refugeServerUnixTime > TimeSpan.Zero))
                    {
                        long elapsed = Environment.TickCount64 - _nicovideoServerUnixTimeTick;
                        at = _nicovideoServerUnixTime + TimeSpan.FromMilliseconds(elapsed > 0 ? elapsed : 0);
                        return true;
                    }
                }
                at = TimeSpan.Zero;
                return false;
            }
        }

        static void Main(string[] args)
        {
#if !DO_NOT_SUPPRESS_TRACE
            if (!OperatingSystem.IsWindows())
            {
                // トレースがsyslogに出力されて煩わしいため
                Trace.Listeners.Clear();
            }
#endif
            Process parentProcess = null;
            string unixPipePath = null;
            void cleanup()
            {
                string path = Interlocked.Exchange(ref unixPipePath, null);
                if (path != null)
                {
                    try
                    {
                        File.Delete(path);
                    }
                    catch { }
                }
            }
            var commands = new BlockingCollection<string>();
            string pipeName = null;
            bool intermittent = false;
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] == "-p" && i + 1 < args.Length && parentProcess == null)
                {
                    // 親プロセスの不正終了を監視する
                    try
                    {
                        parentProcess = Process.GetProcessById(int.Parse(args[++i]));
                        parentProcess.Exited += (sender, e) =>
                        {
                            // 非常時なので雑に落とす
                            Trace.WriteLine("Parent process exited!");
                            cleanup();
                            Environment.Exit(1);
                        };
                        parentProcess.EnableRaisingEvents = true;
                        if (parentProcess.HasExited)
                        {
                            Trace.WriteLine("Parent process exited!");
                            cleanup();
                            Environment.Exit(1);
                        }
                    }
                    catch (Exception e)
                    {
                        Console.Error.WriteLine("Error: " + e.Message);
                        Environment.Exit(1);
                    }
                }
                else if (args[i] == "-d" && i + 1 < args.Length)
                {
                    // 設定ファイルなどを置くディレクトリを指定する
                    Settings.BaseDirectory = args[++i];
                }
                else if (args[i] == "-c" && i + 1 < args.Length && commands.Count == 0)
                {
                    // 単発コマンドモード
                    commands.Add(args[++i]);
                }
                else if (args[i] == "-n" && i + 1 < args.Length)
                {
                    // 入力を名前付きパイプなどで待ち受ける
                    pipeName = args[++i];
                }
                else if (args[i] == "-i")
                {
                    // 実況ストリームを断続的に出力する
                    intermittent = true;
                }
                else if (args[i] == "--post-as-anon")
                {
                    // 匿名で投稿する
                    _postAsAnonymous = true;
                }
                else if (args[i] == "--post-drop-dup")
                {
                    // 前回と同じ投稿を拒否する
                    _postDropDuplicate = true;
                }
                else if (args[i] == "--post-interval" && i + 1 < args.Length && int.TryParse(args[i + 1], out _postIntervalMsec) && _postIntervalMsec >= 0)
                {
                    // 投稿間隔を制限する
                    i++;
                }
                else if (args[i] == "--post-maxlen" && i + 1 < args.Length && int.TryParse(args[i + 1], out _postMaxlen) && _postMaxlen >= 0)
                {
                    // 投稿コメントの長さを制限する
                    i++;
                }
                else
                {
                    Console.Error.WriteLine("Usage: jkcnsl [-p pid][-d base_dir][-c cmd][-n pipe_name][-i][--post-as-anon][--post-drop-dup][--post-interval msec][--post-maxlen len]");
                    Environment.Exit(2);
                }
            }

            if (!OperatingSystem.IsWindows() && Settings.BaseDirectory == null)
            {
                Settings.BaseDirectory = UnixDefaultBaseDirectory;
            }
            if (Settings.BaseDirectory != null && !Directory.Exists(Settings.BaseDirectory))
            {
                Console.Error.WriteLine("Warning: Base directory '" + Settings.BaseDirectory + "' does not exist.");
            }

            bool singleCommand = commands.Count > 0;
            NamedPipeServerStream pipeServer = null;
            if (pipeName != null && !singleCommand)
            {
                try
                {
                    if (OperatingSystem.IsWindows())
                    {
                        pipeServer = new NamedPipeServerStream(pipeName, PipeDirection.In, 1);
                    }
                    else
                    {
                        // NamedPipeServerStreamは実装がUNIXドメインソケットでFIFOファイルは未サポートなので普通のファイルを利用する
                        // ファイルは既存であってはならない
                        pipeName = Path.Join(Settings.BaseDirectory, pipeName);
                        using (File.Open(pipeName, FileMode.CreateNew)) { }
                        Interlocked.Exchange(ref unixPipePath, pipeName);
                    }
                }
                catch (Exception e)
                {
                    Console.Error.WriteLine("Error: " + e.Message);
                    Environment.Exit(1);
                }
            }

            Console.CancelKeyPress += (sender, e) => cleanup();
            Console.InputEncoding = Encoding.UTF8;
            Console.OutputEncoding = Encoding.UTF8;
            var quitCts = new CancellationTokenSource();

            Task processTask = Task.Run(async () =>
            {
                try
                {
                    // 標準入力の各行の先頭文字を命令、それ以外を引数とするコマンドを処理し、結果を標準出力する
                    // 汎用のコマンド:
                    //  '+' 処理中のコマンドに入力を与える。処理中でなければ何もしない
                    //  'c' 処理中のコマンドを終了させる。処理中でなければ何もしない
                    // 結果:
                    //  '-' 出力
                    //  '.' 処理が終了した
                    //  '!' 処理が異常終了した
                    //  '?' 不明なコマンドだった
                    foreach (string comm in commands.GetConsumingEnumerable(quitCts.Token))
                    {
                        quitCts.Token.ThrowIfCancellationRequested();
                        Settings.Instance.Load();
                        switch (comm.FirstOrDefault())
                        {
                            case 'G':
                                {
                                    string[] arg = comm.Substring(1).Split(new char[] { ' ' }, 2);
                                    await GetHttpGetStringAsync(arg[0], arg.Length >= 2 ? arg[1] : "", quitCts.Token);
                                }
                                break;
                            case 'L':
                                {
                                    try
                                    {
                                        string[] arg = comm.Substring(1).Split(new char[] { ' ' }, 2);
                                        // ここから結果の出力まで実況ストリーム
                                        ResponseLines.Add("*");
                                        string cacheUrl = Settings.Instance.cache_server_url;
                                        if (!string.IsNullOrEmpty(cacheUrl))
                                        {
                                            // キャッシュサーバー経由: 避難所プロトコルで接続
                                            if (!Regex.IsMatch(arg[0], "^(?:ch|co|lv)[0-9]+$"))
                                            {
                                                ResponseLines.Add("!");
                                            }
                                            else
                                            {
                                                string refugeUrl = cacheUrl.TrimEnd('/') + "/watch/" + arg[0];
                                                ResponseLines.Add(await GetRefugeStreamAsync(refugeUrl, commands, new StreamMixingInfo(), quitCts.Token, suppressXRefuge: true, useCacheAuthentication: true));
                                            }
                                        }
                                        else
                                        {
                                            ResponseLines.Add(await GetNicovideoStreamAsync(arg[0], arg.Length >= 2 ? arg[1] : "", commands, new StreamMixingInfo(), quitCts.Token));
                                        }
                                    }
                                    finally
                                    {
                                        Settings.Instance.Load();
                                    }
                                }
                                break;
                            case 'R':
                                {
                                    try
                                    {
                                        string[] arg = comm.Substring(1).Split(new char[] { ' ' }, 4);
                                        // 避難所の種類によって解釈を変える。現在は"R1""R2"のみ
                                        if (arg.Length < 2 || (arg[0] != "1" && arg[0] != "2"))
                                        {
                                            ResponseLines.Add("!");
                                            break;
                                        }
                                        // ここから結果の出力まで実況ストリーム
                                        ResponseLines.Add("*");
                                        if (arg[0] == "2" && arg.Length >= 3)
                                        {
                                            // 混合
                                            await GetNicovideoRefugeMixedStreamAsync(arg[1], arg[2], arg.Length >= 4 ? arg[3] : "", commands, quitCts.Token);
                                            break;
                                        }
                                        // 避難所のみ。"R2"のときは混合時と同様に転送されたコメントを捨てる
                                        ResponseLines.Add(await GetRefugeStreamAsync(arg[1], commands, new StreamMixingInfo { dropForwardedChat = arg[0] == "2" }, quitCts.Token));
                                    }
                                    finally
                                    {
                                        Settings.Instance.Load();
                                    }
                                }
                                break;
                            case 'S':
                                {
                                    string[] arg = comm.Substring(1).Split(new char[] { ' ' }, 2);
                                    if (arg.Length < 2)
                                    {
                                        if (arg[0] == "nicovideo_cookie")
                                        {
                                            // クッキーを削除
                                            Settings.Instance.nicovideo_cookie = null;
                                        }
                                        else if (arg[0] == "useragent")
                                        {
                                            Settings.Instance.useragent = null;
                                        }
                                        else if (arg[0] == "cache_server_url")
                                        {
                                            Settings.Instance.cache_server_url = null;
                                        }
                                        else if (arg[0] == "cache_commentable")
                                        {
                                            Settings.Instance.cache_commentable = false;
                                        }
                                        else if (arg[0] == "http_get_timeout_sec")
                                        {
                                            Settings.Instance.http_get_timeout_sec = 0;
                                        }
                                        else if (arg[0] == "web_socket_timeout_sec")
                                        {
                                            Settings.Instance.web_socket_timeout_sec = 0;
                                        }
                                        else if (arg[0].Length == 0)
                                        {
                                            // すべての設定を出力
                                            if (Settings.Instance.nicovideo_cookie != null)
                                            {
                                                ResponseLines.Add("-nicovideo_cookie " + Settings.Instance.nicovideo_cookie);
                                            }
                                            ResponseLines.Add("-useragent " + (Settings.Instance.useragent ?? UserAgent));
                                            ResponseLines.Add("-http_get_timeout_sec " + (Settings.Instance.http_get_timeout_sec == 0 ? HttpGetTimeoutSec : Settings.Instance.http_get_timeout_sec).ToString(CultureInfo.InvariantCulture));
                                            ResponseLines.Add("-web_socket_timeout_sec " + (Settings.Instance.web_socket_timeout_sec == 0 ? WebSocketTimeoutSec : Settings.Instance.web_socket_timeout_sec).ToString(CultureInfo.InvariantCulture));
                                            if (Settings.Instance.cache_server_url != null)
                                            {
                                                ResponseLines.Add("-cache_server_url " + Settings.Instance.cache_server_url);
                                            }
                                            ResponseLines.Add("-cache_commentable " + (Settings.Instance.cache_commentable ? "true" : "false"));
                                            ResponseLines.Add(".");
                                            break;
                                        }
                                        else
                                        {
                                            ResponseLines.Add("!");
                                            break;
                                        }
                                    }
                                    else
                                    {
                                        // 設定を変更
                                        double d;
                                        if (arg[0] == "nicovideo_cookie" && !ContainsControlChars(arg[1]))
                                        {
                                            Settings.Instance.nicovideo_cookie = arg[1];
                                        }
                                        else if (arg[0] == "useragent" && !ContainsControlChars(arg[1]))
                                        {
                                            // 値が空(末尾に空白がある)ときは引数なしと同じく既定値に戻す
                                            Settings.Instance.useragent = arg[1].Length > 0 ? arg[1] : null;
                                        }
                                        else if (arg[0] == "cache_server_url")
                                        {
                                            Settings.Instance.cache_server_url = arg[1];
                                        }
                                        else if (arg[0] == "cache_commentable" && (arg[1] == "true" || arg[1] == "false"))
                                        {
                                            Settings.Instance.cache_commentable = arg[1] == "true";
                                        }
                                        else if (arg[0] == "http_get_timeout_sec" && double.TryParse(arg[1], NumberStyles.Float, CultureInfo.InvariantCulture, out d) && double.IsFinite(d))
                                        {
                                            Settings.Instance.http_get_timeout_sec = Math.Min(Math.Max(d, HttpGetTimeoutSec * 0.1), HttpGetTimeoutSec * 10.0);
                                        }
                                        else if (arg[0] == "web_socket_timeout_sec" && double.TryParse(arg[1], NumberStyles.Float, CultureInfo.InvariantCulture, out d) && double.IsFinite(d))
                                        {
                                            Settings.Instance.web_socket_timeout_sec = Math.Min(Math.Max(d, WebSocketTimeoutSec * 0.1), WebSocketTimeoutSec * 10.0);
                                        }
                                        else
                                        {
                                            ResponseLines.Add("!");
                                            break;
                                        }
                                    }
                                    try
                                    {
                                        Settings.Instance.Save();
                                        ResponseLines.Add(".");
                                    }
                                    catch (Exception e)
                                    {
                                        Trace.WriteLine(e.ToString());
                                        // Keep the in-memory state consistent with the
                                        // file and let callers (including the GUI) retry.
                                        Settings.Instance.Load();
                                        ResponseLines.Add("!");
                                    }
                                }
                                break;
                            case '+':
                            case 'c':
                                break;
                            default:
                                ResponseLines.Add("?");
                                break;
                        }
                    }
                }
                catch (OperationCanceledException) when (quitCts.IsCancellationRequested) { }
                catch (Exception e)
                {
                    Trace.WriteLine(e.ToString());
                    quitCts.Cancel();
                }
                finally
                {
                    ResponseLines.CompleteAdding();
                }
            });

            // 確実に終了するため標準出力は別スレッド
            Task writeTask = Task.Run(() =>
            {
                try
                {
                    bool streaming = false;
                    var pendingLines = new List<string>();
                    int waitTick = Environment.TickCount & int.MaxValue;
                    foreach (string response in ResponseLines.GetConsumingEnumerable(quitCts.Token))
                    {
                        quitCts.Token.ThrowIfCancellationRequested();
                        bool done = false;
                        if (response[0] == '*')
                        {
                            streaming = true;
                        }
                        else if (response[0] == '-')
                        {
                            pendingLines.Add(response);
                        }
                        else
                        {
                            done = true;
                        }
                        if (intermittent && streaming)
                        {
                            for (; ; )
                            {
                                int tick = Environment.TickCount & int.MaxValue;
                                if ((done && pendingLines.Count > 0) || ((tick - waitTick) & int.MaxValue) >= (pendingLines.Count > 0 ? 200 : 1000))
                                {
                                    // 80文字のヘッダをつける
                                    string head = "<!-- L=" + pendingLines.Sum(a => Encoding.UTF8.GetByteCount(a) - (singleCommand ? 1 : 0)) + ";N=" + pendingLines.Count;
                                    head += new string(' ', Math.Max(1, 76 - head.Length)) + "-->";
                                    // 単発コマンド時は接頭辞をつけない
                                    Console.WriteLine((singleCommand ? "" : "-") + head);
                                    pendingLines.ForEach(a => Console.WriteLine(singleCommand ? a.Substring(1) : a));
                                    pendingLines.Clear();
                                    waitTick = tick;
                                }
                                // ブロックしないように
                                if (done || ResponseLines.Count > 0)
                                {
                                    break;
                                }
                                Thread.Sleep(200);
                                quitCts.Token.ThrowIfCancellationRequested();
                            }
                        }
                        else
                        {
                            // 単発コマンド時は接頭辞をつけない
                            pendingLines.ForEach(a => Console.WriteLine(singleCommand ? a.Substring(1) : a));
                            pendingLines.Clear();
                        }
                        if (done)
                        {
                            if (singleCommand)
                            {
                                // 終了
                                cleanup();
                                Environment.Exit(response[0] == '?' ? 2 : response[0] == '.' ? 0 : 1);
                            }
                            Console.WriteLine(response);
                            streaming = false;
                        }
                    }
                }
                catch (OperationCanceledException) when (quitCts.IsCancellationRequested) { }
                catch (Exception e)
                {
                    Trace.WriteLine(e.ToString());
                    quitCts.Cancel();
                }
            });

            if (singleCommand)
            {
                // -c は標準入力を読まず、実行済みの単発コマンドが完了するまで待機する。
                // ブラウザ認証のような対話的な処理でも、EOFによるキャンセルを防ぐ。
                commands.CompleteAdding();
                Task.WaitAll(new Task[] { processTask, writeTask });
                cleanup();
                if (quitCts.IsCancellationRequested)
                {
                    Environment.Exit(1);
                }
                return;
            }

            if (pipeName != null)
            {
                const int MaxPipeLineBytes = 1024 * 1024;
                bool ReadLine(Stream s, ref bool quit)
                {
                    var buf = new byte[64];
                    int bufCount = 0;
                    bool overflow = false;
                    for (int b; (b = s.ReadByte()) >= 0; )
                    {
                        if (b == 0x0A)
                        {
                            if (overflow)
                            {
                                Trace.WriteLine("Pipe line exceeded maximum length and was discarded.");
                                return true;
                            }
                            string comm = "";
                            try
                            {
                                comm = Encoding.UTF8.GetString(buf, 0, bufCount - (bufCount > 0 && buf[bufCount - 1] == 0x0D ? 1 : 0));
                            }
                            catch { }
                            if (comm.Length == 0)
                            {
                                // Ignore blank LF/CRLF input just as a separator;
                                // there is no command character to inspect.
                                return true;
                            }
                            if (comm[0] == 'q')
                            {
                                quit = true;
                                Trace.WriteLine("Quit");
                                // 終了
                                return true;
                            }
                            commands.Add(comm);
                            return true;
                        }
                        if (overflow)
                        {
                            continue;
                        }
                        if (bufCount >= MaxPipeLineBytes)
                        {
                            overflow = true;
                            continue;
                        }
                        if (bufCount >= buf.Length)
                        {
                            var newBuf = new byte[Math.Min(buf.Length * 2, MaxPipeLineBytes)];
                            buf.CopyTo(newBuf, 0);
                            buf = newBuf;
                        }
                        buf[bufCount++] = (byte)b;
                    }
                    return false;
                }

                if (OperatingSystem.IsWindows())
                {
                    // 入力を名前付きパイプで待ち受ける
                    using (pipeServer)
                    {
                        for (bool quit = false; !quit && !quitCts.IsCancellationRequested; )
                        {
                            try
                            {
                                // 接続ごとにコマンドを1行だけ読んで切断する
                                pipeServer.WaitForConnection();
                                ReadLine(pipeServer, ref quit);
                            }
                            catch (IOException e)
                            {
                                Trace.WriteLine(e.ToString());
                            }
                            finally
                            {
                                if (pipeServer.IsConnected)
                                {
                                    try
                                    {
                                        pipeServer.Disconnect();
                                    }
                                    catch (IOException) { }
                                }
                            }
                        }
                    }
                }
                else
                {
                    // 書き込まれたコマンドをファイルから定期的に読んでクリアする
                    while (!quitCts.IsCancellationRequested)
                    {
                        Thread.Sleep(500);
                        FileStream fs = null;
                        try
                        {
                            // flock(LOCK_EX)相当で排他ロックされる
                            fs = File.Open(pipeName, FileMode.Open);
                        }
                        catch (FileNotFoundException)
                        {
                            Trace.WriteLine("Pipe file not found.");
                            break;
                        }
                        catch (IOException) { }
                        if (fs != null)
                        {
                            using (fs)
                            {
                                bool quit = false;
                                bool read = false;
                                long consumedPos = 0;
                                while (ReadLine(fs, ref quit) && !quit)
                                {
                                    read = true;
                                    consumedPos = fs.Position;
                                }
                                if (quit)
                                {
                                    cleanup();
                                    break;
                                }
                                if (read)
                                {
                                    long remaining = fs.Length - consumedPos;
                                    if (remaining > 0)
                                    {
                                        byte[] tail = new byte[remaining];
                                        fs.Position = consumedPos;
                                        int n = 0;
                                        while (n < tail.Length)
                                        {
                                            int r = fs.Read(tail, n, tail.Length - n);
                                            if (r <= 0) break;
                                            n += r;
                                        }
                                        fs.Position = 0;
                                        fs.Write(tail, 0, n);
                                        fs.SetLength(n);
                                    }
                                    else
                                    {
                                        fs.SetLength(0);
                                    }
                                    fs.Flush();
                                }
                            }
                        }
                    }
                }
            }
            else
            {
                // 標準入力はブロックさせずに読み続ける
                for (; ; )
                {
                    string comm = Console.ReadLine();
                    if (comm == null || comm.FirstOrDefault() == 'q')
                    {
                        Trace.WriteLine("Quit");
                        // 終了
                        break;
                    }
                    if (comm.Length == 0)
                    {
                        // Ignore blank lines just as the named-pipe input does.
                        continue;
                    }
                    commands.Add(comm);
                }
            }
            quitCts.Cancel();

            // すこし待つ
            Task.WaitAll(new Task[] { processTask, writeTask }, TimeSpan.FromSeconds(8));
        }

        /// <summary>汎用のHTTP-GET</summary>
        static async Task GetHttpGetStringAsync(string uri, string cookie, CancellationToken ct)
        {
            string ret;
            try
            {
                ret = await HttpClientGetStringAsync(uri, cookie, ct);
            }
            catch
            {
                ct.ThrowIfCancellationRequested();
                ResponseLines.Add("!");
                return;
            }
            foreach (string r in ret.Replace("\r", "").Split('\n'))
            {
                ResponseLines.Add("-" + r);
            }
            ResponseLines.Add(".");
        }

        /// <summary>実況ストリーム(混合)</summary>
        static async Task GetNicovideoRefugeMixedStreamAsync(string webSocketUrl, string lvId, string nicovideoCookie, BlockingCollection<string> commands, CancellationToken ct)
        {
            var stateLock = new object();
            bool closing = false;
            using var nicovideoCommands = new BlockingCollection<string>();
            using var refugeCommands = new BlockingCollection<string>();
            using var pollingCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var pollingAsync = async () =>
            {
                try
                {
                    while (!pollingCts.Token.IsCancellationRequested)
                    {
                        // 入力を複写して転送
                        string comm;
                        while (commands.TryTake(out comm))
                        {
                            if (comm.FirstOrDefault() == 'c')
                            {
                                lock (stateLock)
                                {
                                    closing = true;
                                }
                            }
                            nicovideoCommands.Add(comm);
                            refugeCommands.Add(comm);
                        }
                        await Task.Delay(100, pollingCts.Token);
                    }
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                }
            };

            var mixingInfo = new StreamMixingInfo
            {
                dropForwardedChat = true,
                ignoreUnspecifiedDestinationPost = true
            };
            bool nicovideoConnected = false;
            bool nicovideoInitialized = false;
            bool refugeConnected = false;
            bool refugeInitialized = false;
            var nicovideoAsync = async () =>
            {
                // 入力の指示により閉じられるか両方未接続になるまで
                while (true)
                {
                    lock (stateLock)
                    {
                        if (closing)
                        {
                            break;
                        }
                        nicovideoConnected = true;
                        nicovideoInitialized = true;
                    }
                    string cacheUrl = Settings.Instance.cache_server_url;
                    bool failed;
                    if (!string.IsNullOrEmpty(cacheUrl))
                    {
                        if (!Regex.IsMatch(lvId, "^(?:ch|co|lv)[0-9]+$"))
                        {
                            failed = true;
                        }
                        else
                        {
                            string cacheRefugeUrl = cacheUrl.TrimEnd('/') + "/watch/" + lvId;
                            failed = await GetRefugeStreamAsync(cacheRefugeUrl, nicovideoCommands, mixingInfo, ct, suppressXRefuge: true, useCacheAuthentication: true) != ".";
                        }
                    }
                    else
                    {
                        failed = await GetNicovideoStreamAsync(lvId, nicovideoCookie, nicovideoCommands, mixingInfo, ct) != ".";
                    }
                    lock (stateLock)
                    {
                        nicovideoConnected = false;
                    }
                    // 適当なタグをでっちあげて切断を通知
                    ResponseLines.Add("-<x_disconnect status=\"" + (failed ? 1 : 0) + "\" />");
                    for (int wait = MixedStreamReconnectionSec * 5; wait > 0; wait--)
                    {
                        lock (stateLock)
                        {
                            if (closing || (refugeInitialized && !refugeConnected))
                            {
                                break;
                            }
                        }
                        await Task.Delay(200, ct);
                        // 入力を捨てる
                        string comm;
                        while (nicovideoCommands.TryTake(out comm)) { }
                    }
                    lock (stateLock)
                    {
                        if (closing || (refugeInitialized && !refugeConnected))
                        {
                            closing = true;
                            break;
                        }
                    }
                }
            };
            var refugeAsync = async () =>
            {
                // 入力の指示により閉じられるか両方未接続になるまで
                while (true)
                {
                    lock (stateLock)
                    {
                        if (closing)
                        {
                            break;
                        }
                        refugeConnected = true;
                        refugeInitialized = true;
                    }
                    bool failed = await GetRefugeStreamAsync(webSocketUrl, refugeCommands, mixingInfo, ct) != ".";
                    lock (stateLock)
                    {
                        refugeConnected = false;
                    }
                    // 適当なタグをでっちあげて切断を通知
                    ResponseLines.Add("-<x_disconnect status=\"" + (failed ? 1 : 0) + "\" refuge=\"1\" />");
                    for (int wait = MixedStreamReconnectionSec * 5; wait > 0; wait--)
                    {
                        lock (stateLock)
                        {
                            if (closing || (nicovideoInitialized && !nicovideoConnected))
                            {
                                break;
                            }
                        }
                        await Task.Delay(200, ct);
                        // 入力を捨てる
                        string comm;
                        while (refugeCommands.TryTake(out comm)) { }
                    }
                    lock (stateLock)
                    {
                        if (closing || (nicovideoInitialized && !nicovideoConnected))
                        {
                            closing = true;
                            break;
                        }
                    }
                }
            };

            Task pollingTask = pollingAsync();
            try
            {
                await Task.WhenAll(new Task[] { nicovideoAsync(), refugeAsync() });
            }
            finally
            {
                pollingCts.Cancel();
                await pollingTask;
            }
            ResponseLines.Add(".");
        }

        /// <summary>実況ストリーム(.nicovideo.jp)</summary>
        static async Task<string> GetNicovideoStreamAsync(string lvId, string cookie, BlockingCollection<string> commands, StreamMixingInfo mixingInfo, CancellationToken ct)
        {
            string webSocketUrl = null;
            WatchEmbeddedUser embeddedUser = null;
            if (Regex.IsMatch(lvId, "^(?:ch|co|lv)[0-9]+$"))
            {
                // 視聴セッション情報を取得
                try
                {
                    // 設定でcookieが指定されているときcookie引数は使わない
                    cookie = Settings.Instance.nicovideo_cookie ?? cookie;

                    string ret = await HttpClientGetStringAsync("https://live.nicovideo.jp/watch/" + lvId, cookie, ct);
                    Match match = Regex.Match(ret, "<script(?= )([^>]*? id=\"embedded-data\"[^>]*)>");
                    if (match.Success)
                    {
                        match = Regex.Match(match.Groups[1].Value, " data-props=\"([^\"]*)\"");
                        if (match.Success)
                        {
                            var js = new DataContractJsonSerializerWrapper<WatchEmbedded>();
                            WatchEmbedded embedded = js.ReadValue(Encoding.UTF8.GetBytes(HttpUtility.HtmlDecode(match.Groups[1].Value)));
                            // 一応ドメインを検査しておく(スクレイピングなので。また、cookieを送信するため)
                            if (embedded.site != null && embedded.site.relive != null &&
                                Regex.IsMatch(embedded.site.relive.webSocketUrl ?? "", @"^wss://[0-9A-Za-z.-]+\.nicovideo\.jp/"))
                            {
                                webSocketUrl = embedded.site.relive.webSocketUrl;
                                embeddedUser = embedded.user;
                            }
                        }
                    }
                }
                catch (Exception e)
                {
                    ct.ThrowIfCancellationRequested();
                    Trace.WriteLine(e.ToString());
                }
            }
            if (webSocketUrl == null)
            {
                return "!";
            }

            using (var watchSession = new ClientWebSocket())
            using (var msEntry = new MemoryStream())
            using (var msSegmentOwner = new MemoryStream())
            using (var msPrefetchOwner = new MemoryStream())
            using (var closeCts = new CancellationTokenSource())
            using (var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, closeCts.Token))
            {
                MemoryStream msSegment = msSegmentOwner;
                MemoryStream msPrefetch = msPrefetchOwner;
                Task pollingTask = null;
                Task<WebSocketReceiveResult> watchRecvTask = null;
                Task entryTask = null;
                Task segmentTask = null;
                Task prefetchTask = null;
                Stream entryStream = null;
                Stream segmentStream = null;
                Stream prefetchStream = null;
                HttpClient client = null;
                bool clientIsSameSite = false;

                try
                {
                    // Frameworkはここで例外になる("error"が返るのでUAは必須)
                    watchSession.Options.SetRequestHeader("User-Agent", Settings.Instance.useragent ?? UserAgent);
                    watchSession.Options.SetRequestHeader("Accept", "*/*");
                    // 視聴ページから接続するようなコンテキスト
                    watchSession.Options.SetRequestHeader("Cache-Control", "no-cache");
                    watchSession.Options.SetRequestHeader("Origin", "https://live.nicovideo.jp");
                    watchSession.Options.SetRequestHeader("Sec-Fetch-Dest", "empty");
                    watchSession.Options.SetRequestHeader("Sec-Fetch-Mode", "websocket");
                    watchSession.Options.SetRequestHeader("Sec-Fetch-Site", "same-site");
                    if (cookie.Length > 0)
                    {
                        watchSession.Options.SetRequestHeader("Cookie", cookie);
                    }
                    // 視聴セッションに接続
                    await DoWebSocketAction(async ct => await watchSession.ConnectAsync(new Uri(webSocketUrl), WebSocketInvoker, ct), ct);
                    await DoWebSocketAction(async ct => await watchSession.SendAsync(new ArraySegment<byte>(Encoding.UTF8.GetBytes(
                                            "{\"type\":\"startWatching\",\"data\":{\"reconnect\":false}}")),
                                            WebSocketMessageType.Text, true, ct), ct);

                    string viewUri = null;
                    var vposBaseUnixTime = TimeSpan.Zero;
                    string hashedUserId = null;
                    int keepSeatIntervalSec = 0;
                    int keepSeatTick = 0;
                    var readEntryBuf = new byte[512];
                    var readSegmentBuf = new byte[512];
                    var readPrefetchBuf = new byte[512];
                    var watchBuf = new byte[MaxAcceptableWebSocketPayloadSize];
                    int watchCount = 0;
                    var serverUnixTime = TimeSpan.Zero;
                    long serverUnixTimeTick = 0;
                    bool wroteFirstChat = false;
                    bool wroteLiveChat = false;

                    var jsWatchSessionPost = new DataContractJsonSerializerWrapper<WatchSessionPost>();
                    var jsWatchSessionResult = new DataContractJsonSerializerWrapper<WatchSessionResult>();
                    var jsWatchSessionResultForError = new DataContractJsonSerializerWrapper<WatchSessionResultForError>();
                    var jsWatchSessionResultForMessageServer = new DataContractJsonSerializerWrapper<WatchSessionResultForMessageServer>();
                    var jsWatchSessionResultForSeat = new DataContractJsonSerializerWrapper<WatchSessionResultForSeat>();
                    var jsWatchSessionResultForServerTime = new DataContractJsonSerializerWrapper<WatchSessionResultForServerTime>();

                    string nextAt = "now";
                    bool closed = false;
                    while (!closed && (viewUri == null || entryTask != null || nextAt != null))
                    {
                        var gracefulClose = async () =>
                        {
                            if (!closed)
                            {
                                watchRecvTask = await StreamHelpers.CloseGracefullyAsync(watchSession, watchRecvTask,
                                    TimeSpan.FromSeconds(ClampTimeoutSec(Settings.Instance.web_socket_timeout_sec, WebSocketTimeoutSec)),
                                    TimeSpan.FromSeconds(WebSocketCloseWaitSec), linkedCts.Token);
                                closed = true;
                            }
                        };
                        bool watchReceived = false;
                        ChunkedMessage chunkedMessage = null;
                        {
                            ct.ThrowIfCancellationRequested();
                            int keepSeatElapsed = ((Environment.TickCount & int.MaxValue) - keepSeatTick) & int.MaxValue;
                            if (keepSeatIntervalSec > 0 && keepSeatElapsed > keepSeatIntervalSec * 1000)
                            {
                                // 座席を維持
                                Trace.WriteLine("keepSeat");
                                await DoWebSocketAction(async ct => await watchSession.SendAsync(new ArraySegment<byte>(Encoding.UTF8.GetBytes(
                                                        "{\"type\":\"keepSeat\"}")), WebSocketMessageType.Text, true, ct), ct);
                                keepSeatTick = Environment.TickCount & int.MaxValue;
                            }

                            pollingTask = pollingTask ?? Task.Delay(200, linkedCts.Token);
                            watchRecvTask = watchRecvTask ?? watchSession.ReceiveAsync(new ArraySegment<byte>(watchBuf, watchCount, watchBuf.Length - watchCount), linkedCts.Token);
                            if (entryTask == null && viewUri != null)
                            {
                                if (client == null)
                                {
                                    client = NicovideoClientInstance;
                                    client.DefaultRequestHeaders.Clear();
                                    client.DefaultRequestHeaders.Add("User-Agent", Settings.Instance.useragent ?? UserAgent);
                                    client.DefaultRequestHeaders.Add("Accept", "*/*");
                                    // 視聴ページからフェッチするようなコンテキスト。おそらくCDN送りになるのでプライベートな情報はつけない
                                    client.DefaultRequestHeaders.Add("Cache-Control", "no-cache");
                                    client.DefaultRequestHeaders.Add("Origin", "https://live.nicovideo.jp");
                                    client.DefaultRequestHeaders.Add("Referer", "https://live.nicovideo.jp/");
                                    client.DefaultRequestHeaders.Add("Sec-Fetch-Dest", "empty");
                                    client.DefaultRequestHeaders.Add("Sec-Fetch-Mode", "cors");
                                    clientIsSameSite = Regex.IsMatch(viewUri, @"^https://[0-9A-Za-z.-]+\.nicovideo\.jp/");
                                    client.DefaultRequestHeaders.Add("Sec-Fetch-Site", clientIsSameSite ? "same-site" : "cross-site");
                                }
                                // プレイリスト接続開始
                                entryTask = client.GetStreamAsync(viewUri + "?at=" + nextAt, linkedCts.Token);
                                nextAt = null;
                            }
                            Task completedTask = await Task.WhenAny((new Task[] { pollingTask, watchRecvTask, entryTask, segmentTask, prefetchTask }).Where(a => a != null));
                            if (completedTask == pollingTask)
                            {
                                // 定期的に入力をチェック
                                await pollingTask;
                                pollingTask = null;
                                string comm;
                                while (commands.TryTake(out comm))
                                {
                                    if (comm.FirstOrDefault() == 'c')
                                    {
                                        // 閉じる
                                        await gracefulClose();
                                        break;
                                    }
                                    string dest_, color_, font_, position_, size_, text_;
                                    bool isAnonymous_;
                                    if (comm.FirstOrDefault() == '+' &&
                                        ParsePostComment(comm.Substring(1), out dest_, out color_, out font_, out isAnonymous_, out position_, out size_, out text_) &&
                                        (dest_ == "nico" || !mixingInfo.ignoreUnspecifiedDestinationPost))
                                    {
                                        // コメント投稿
                                        if ((dest_ != "nico" && dest_ != null) || vposBaseUnixTime <= TimeSpan.Zero || serverUnixTime < vposBaseUnixTime)
                                        {
                                            // 投稿拒否
                                            ResponseLines.Add("-<chat_result status=\"1\" />");
                                        }
                                        else
                                        {
                                            int limitStatus = TryAcquirePostRateLimit(text_);
                                            if (limitStatus != 0)
                                            {
                                                ResponseLines.Add("-<chat_result status=\"" + limitStatus + "\" />");
                                            }
                                            else
                                            {
                                                // vposは10msec単位。内部時計のずれに影響されないようにサーバ時刻を基準に補正
                                                long elapsedMs = Environment.TickCount64 - serverUnixTimeTick;
                                                int vpos = (int)((serverUnixTime - vposBaseUnixTime).TotalMilliseconds / 10.0) + (int)((elapsedMs > 0 ? elapsedMs : 0) / 10);
                                                var ms = new MemoryStream();
                                                jsWatchSessionPost.WriteValue(ms, new WatchSessionPost()
                                                {
                                                    data = new WatchSessionPostData()
                                                    {
                                                        color = color_,
                                                        font = font_,
                                                        isAnonymous = isAnonymous_ || _postAsAnonymous,
                                                        position = position_,
                                                        size = size_,
                                                        text = text_,
                                                        vpos = vpos
                                                    },
                                                    type = "postComment"
                                                });
                                                byte[] post = ms.ToArray();
                                                Trace.WriteLine(Encoding.UTF8.GetString(post));
                                                await DoWebSocketAction(async ct => await watchSession.SendAsync(new ArraySegment<byte>(post), WebSocketMessageType.Text, true, ct), ct);
                                            }
                                        }
                                    }
                                }
                            }
                            else if (completedTask == watchRecvTask)
                            {
                                WebSocketReceiveResult ret = await watchRecvTask;
                                watchRecvTask = null;
                                if (ret.MessageType != WebSocketMessageType.Text || watchCount + ret.Count > watchBuf.Length || (watchCount + ret.Count == watchBuf.Length && !ret.EndOfMessage))
                                {
                                    // 終了または処理できないフレーム。閉じる
                                    await gracefulClose();
                                }
                                else
                                {
                                    watchCount += ret.Count;
                                    watchReceived = ret.EndOfMessage;
                                }
                            }
                            else if (completedTask == entryTask)
                            {
                                if (entryStream == null)
                                {
                                    // プレイリスト接続完了
                                    entryStream = await (Task<Stream>)entryTask;
                                    entryTask = ReadProtoBufChunkAsync(entryStream, msEntry, readEntryBuf, linkedCts.Token);
                                }
                                else
                                {
                                    MemoryStream ms = await (Task<MemoryStream>)entryTask;
                                    entryTask = null;
                                    if (ms == null)
                                    {
                                        // プレイリスト切断
                                        entryStream.Close();
                                        entryStream = null;
                                        Trace.WriteLine("Playlist stream closed");
                                    }
                                    else
                                    {
                                        // チャンク取得完了
                                        var chunkedEntry = ProtoBuf.Serializer.Deserialize<ChunkedEntry>(ms);
                                        if (chunkedEntry.next != null)
                                        {
                                            nextAt = chunkedEntry.next.at.ToString();
                                            Trace.WriteLine("Playlist next.at = " + nextAt);
                                        }
                                        if (chunkedEntry.segment != null)
                                        {
                                            string segmentUri = chunkedEntry.segment.uri;
                                            Trace.WriteLine("segment.uri = " + segmentUri);
                                            if (Regex.IsMatch(segmentUri, @"^https://[0-9A-Za-z.-]+\.nicovideo\.jp/") != clientIsSameSite)
                                            {
                                                // リクエストヘッダの内容と矛盾してしまうため
                                                throw new NotImplementedException("The domain category of segment.uri is inconsistent with the request header.");
                                            }
                                            // ライブ用途なので速やかに接続開始する
                                            if (segmentTask == null)
                                            {
                                                segmentTask = client.GetStreamAsync(segmentUri, linkedCts.Token);
                                            }
                                            else if (prefetchTask == null)
                                            {
                                                if (prefetchStream != null)
                                                {
                                                    prefetchStream.Close();
                                                    prefetchStream = null;
                                                    Trace.WriteLine("Prefetch skipped");
                                                }
                                                prefetchTask = client.GetStreamAsync(segmentUri, linkedCts.Token);
                                                Trace.WriteLine("Prefetch started");
                                            }
                                        }
                                        entryTask = ReadProtoBufChunkAsync(entryStream, msEntry, readEntryBuf, linkedCts.Token);
                                    }
                                }
                            }
                            else if (completedTask == segmentTask)
                            {
                                if (segmentStream == null)
                                {
                                    // セグメント接続完了
                                    segmentStream = await (Task<Stream>)segmentTask;
                                    segmentTask = ReadProtoBufChunkAsync(segmentStream, msSegment, readSegmentBuf, linkedCts.Token);
                                }
                                else
                                {
                                    MemoryStream ms = await (Task<MemoryStream>)segmentTask;
                                    segmentTask = null;
                                    if (ms == null)
                                    {
                                        // セグメント切断
                                        segmentStream.Close();
                                        Trace.WriteLine("Segment stream closed");
                                        // プリフェッチタスクを引き継ぐ(進行中の読み込みバッファ競合を防ぐためバッファも入れ替える)
                                        segmentTask = prefetchTask;
                                        segmentStream = prefetchStream;
                                        prefetchTask = null;
                                        prefetchStream = null;
                                        (msSegment, msPrefetch) = (msPrefetch, msSegment);
                                        (readSegmentBuf, readPrefetchBuf) = (readPrefetchBuf, readSegmentBuf);
                                        if (segmentTask == null && segmentStream != null)
                                        {
                                            // プリフェッチ済み
                                            chunkedMessage = ProtoBuf.Serializer.Deserialize<ChunkedMessage>(msSegment);
                                            segmentTask = ReadProtoBufChunkAsync(segmentStream, msSegment, readSegmentBuf, linkedCts.Token);
                                        }
                                    }
                                    else
                                    {
                                        chunkedMessage = ProtoBuf.Serializer.Deserialize<ChunkedMessage>(ms);
                                        segmentTask = ReadProtoBufChunkAsync(segmentStream, msSegment, readSegmentBuf, linkedCts.Token);
                                    }
                                }
                            }
                            else
                            {
                                if (prefetchStream == null)
                                {
                                    // プリフェッチセグメント接続完了
                                    prefetchStream = await (Task<Stream>)prefetchTask;
                                    prefetchTask = ReadProtoBufChunkAsync(prefetchStream, msPrefetch, readPrefetchBuf, linkedCts.Token);
                                }
                                else if (await (Task<MemoryStream>)prefetchTask == null)
                                {
                                    // プリフェッチセグメント切断
                                    prefetchTask = null;
                                    prefetchStream.Close();
                                    prefetchStream = null;
                                    Trace.WriteLine("Prefetch stream closed");
                                }
                                else
                                {
                                    // プリフェッチ完了
                                    prefetchTask = null;
                                    Trace.WriteLine("Prefetch done");
                                }
                            }
                        }

                        if (watchReceived)
                        {
                            WatchSessionResult message = jsWatchSessionResult.ReadValue(watchBuf, 0, watchCount);
                            switch (message?.type)
                            {
                                case "disconnect":
                                case "reconnect":
                                    Trace.WriteLine(message.type);
                                    // とりあえず再接続要求も切断扱い
                                    await gracefulClose();
                                    break;
                                case "error":
                                    Trace.WriteLine("error");
                                    {
                                        WatchSessionResultError error = jsWatchSessionResultForError.ReadValue(watchBuf, 0, watchCount)?.data;
                                        if (error != null)
                                        {
                                            Trace.WriteLine(Encoding.UTF8.GetString(watchBuf, 0, watchCount));
                                            if (error.code == "INVALID_MESSAGE")
                                            {
                                                ResponseLines.Add("-<chat_result status=\"1\" />");
                                            }
                                            else if (error.code == "COMMENT_POST_NOT_ALLOWED")
                                            {
                                                ResponseLines.Add("-<chat_result status=\"4\" />");
                                            }
                                        }
                                    }
                                    break;
                                case "messageServer":
                                    Trace.WriteLine("messageServer");
                                    // メッセージサーバの接続先情報
                                    {
                                        WatchSessionResultMessageServer messageServer = jsWatchSessionResultForMessageServer.ReadValue(watchBuf, 0, watchCount)?.data;
                                        if (messageServer != null)
                                        {
                                            if (messageServer.vposBaseTime != null && vposBaseUnixTime <= TimeSpan.Zero)
                                            {
                                                DateTime d;
                                                if (DateTime.TryParse(messageServer.vposBaseTime, CultureInfo.InvariantCulture, out d))
                                                {
                                                    vposBaseUnixTime = d.ToUniversalTime() - new DateTime(1970, 1, 1);
                                                }
                                            }
                                            viewUri = viewUri ?? messageServer.viewUri;
                                            hashedUserId = hashedUserId ?? messageServer.hashedUserId;

                                            // 適当なタグをでっちあげてxmlに変換。本来の"room"メッセージは廃止された
                                            ResponseLines.Add(("-<x_room" +
                                                " thread_id=\"" + lvId + "_" + (long)vposBaseUnixTime.TotalSeconds + "\"" +
                                                (hashedUserId != null ? " hashed_user_id=\"" + HtmlEncodeAmpLtGt(hashedUserId, true) + "\"" : "") +
                                                (embeddedUser != null && embeddedUser.id != null ? " user_id=\"" + HtmlEncodeAmpLtGt(embeddedUser.id, true) + "\"" : "") +
                                                (embeddedUser != null && embeddedUser.nickname != null ? " nickname=\"" + HtmlEncodeAmpLtGt(embeddedUser.nickname, true) + "\"" : "") +
                                                (embeddedUser != null && embeddedUser.isLoggedIn ? " is_logged_in=\"1\"" : "") +
                                                " />").Replace("\n", "&#10;").Replace("\r", "&#13;"));
                                        }
                                    }
                                    break;
                                case "ping":
                                    Trace.WriteLine("ping-pong");
                                    await DoWebSocketAction(async ct => await watchSession.SendAsync(new ArraySegment<byte>(Encoding.UTF8.GetBytes(
                                                            "{\"type\":\"pong\"}")), WebSocketMessageType.Text, true, ct), ct);
                                    break;
                                case "postCommentResult":
                                    Trace.WriteLine("postCommentResult");
                                    // コメント投稿に成功
                                    ResponseLines.Add("-<chat_result status=\"0\" />");
                                    break;
                                case "seat":
                                    Trace.WriteLine("seat");
                                    {
                                        WatchSessionResultSeat seat = jsWatchSessionResultForSeat.ReadValue(watchBuf, 0, watchCount)?.data;
                                        if (seat != null)
                                        {
                                            keepSeatIntervalSec = Math.Min((int)(seat.keepIntervalSec ?? 0), 1000);
                                            keepSeatTick = Environment.TickCount & int.MaxValue;
                                        }
                                    }
                                    break;
                                case "serverTime":
                                    Trace.WriteLine("serverTime");
                                    {
                                        WatchSessionResultServerTime serverTime = jsWatchSessionResultForServerTime.ReadValue(watchBuf, 0, watchCount)?.data;
                                        if (serverTime != null && serverTime.currentMs != null)
                                        {
                                            DateTime d;
                                            if (DateTime.TryParse(serverTime.currentMs, CultureInfo.InvariantCulture, out d))
                                            {
                                                serverUnixTime = d.ToUniversalTime() - new DateTime(1970, 1, 1);
                                                serverUnixTimeTick = Environment.TickCount64;
                                                mixingInfo.SetNicovideoServerTime(serverUnixTime, serverUnixTimeTick);
                                            }
                                        }
                                    }
                                    break;
                            }
                            watchCount = 0;
                        }

                        if (chunkedMessage != null)
                        {
                            if (chunkedMessage.message != null && chunkedMessage.message.chat != null &&
                                chunkedMessage.meta != null && chunkedMessage.meta.at != null &&
                                serverUnixTime > TimeSpan.Zero)
                            {
                                TimeSpan at = chunkedMessage.meta.at.Value.ToUniversalTime() - new DateTime(1970, 1, 1);

                                if (!wroteLiveChat && at >= serverUnixTime)
                                {
                                    if (wroteFirstChat)
                                    {
                                        // 適当なタグをでっちあげて過去のコメントの出力終了を通知
                                        ResponseLines.Add("-<x_past_chat_end />");
                                    }
                                    wroteFirstChat = true;
                                    wroteLiveChat = true;
                                }
                                else if (!wroteFirstChat)
                                {
                                    // 適当なタグをでっちあげて過去のコメントの出力開始を通知
                                    ResponseLines.Add("-<x_past_chat_begin />");
                                    wroteFirstChat = true;
                                }
                                // 混合時は不整合を避けるため片方のサーバ時刻をdate属性値に使う
                                if (wroteLiveChat && mixingInfo.TryGetMixedTimestamp(isNicovideoSide: true, out TimeSpan mixedAt))
                                {
                                    at = mixedAt;
                                }
                                var chat = chunkedMessage.message.chat;
                                string mail = "";
                                if (chat.modifier != null)
                                {
                                    if (chat.modifier.full_color != null)
                                    {
                                        mail += " #" + ((chat.modifier.full_color.r << 16 |
                                                         chat.modifier.full_color.g << 8 |
                                                         chat.modifier.full_color.b) & 0xFFFFFF).ToString("x6");
                                    }
                                    else if (chat.modifier.named_color != default)
                                    {
                                        mail += " " + chat.modifier.named_color;
                                    }
                                    if (chat.modifier.position != default)
                                    {
                                        mail += " " + chat.modifier.position;
                                    }
                                    if (chat.modifier.size != default)
                                    {
                                        mail += " " + chat.modifier.size;
                                    }
                                    if (chat.modifier.font != default)
                                    {
                                        mail += " " + chat.modifier.font;
                                    }
                                    if (chat.modifier.opacity != default)
                                    {
                                        mail += " " + chat.modifier.opacity;
                                    }
                                }

                                // xml形式に変換(もっと賢い方法ありそうだが属性の順序など維持したいので…)
                                ResponseLines.Add(("-<chat" +
                                    " thread=\"" + lvId + "_" + (long)vposBaseUnixTime.TotalSeconds + "\"" +
                                    " no=\"" + chat.no +
                                    "\" vpos=\"" + chat.vpos +
                                    "\" date=\"" + (long)at.TotalSeconds +
                                    "\" date_usec=\"" + (at.Milliseconds * 1000 + at.Microseconds) + "\"" +
                                    (mail.Length > 0 ? " mail=\"" + HtmlEncodeAmpLtGt(mail.Substring(1).ToLowerInvariant(), true) + "\"" : "") +
                                    (!string.IsNullOrEmpty(hashedUserId) && chat.hashed_user_id == hashedUserId ? " yourpost=\"1\"" : "") +
                                    " user_id=\"" + HtmlEncodeAmpLtGt(chat.raw_user_id == 0 ? chat.hashed_user_id : chat.raw_user_id.ToString(), true) + "\"" +
                                    (chat.account_status == dwango.nicolive.chat.data.Chat.AccountStatus.Premium ? " premium=\"1\"" : "") +
                                    (chat.raw_user_id == 0 ? " anonymity=\"1\"" : "") +
                                    ">" + HtmlEncodeAmpLtGt(chat.content) + "</chat>").Replace("\n", "&#10;").Replace("\r", "&#13;"));
                            }
                            // TODO: nicoadなどは落ち着いたら対応
                        }
                    }
                }
                catch (Exception e)
                {
                    ct.ThrowIfCancellationRequested();
                    Trace.WriteLine(e.ToString());
                    return "!";
                }
                finally
                {
                    // タスクをすべて回収
                    closeCts.Cancel();
                    try
                    {
                        await Task.WhenAll((new Task[] { pollingTask, watchRecvTask, entryTask, segmentTask, prefetchTask }).Where(a => a != null));
                    }
                    catch { }

                    // HTTPストリームはusingしていないのでここで閉じる(未回収のTask<Stream>も含めて解放)
                    if (prefetchStream != null)
                    {
                        prefetchStream.Close();
                    }
                    else if (prefetchTask is Task<Stream> pt && pt.IsCompletedSuccessfully)
                    {
                        pt.Result?.Close();
                    }
                    if (segmentStream != null)
                    {
                        segmentStream.Close();
                    }
                    else if (segmentTask is Task<Stream> st && st.IsCompletedSuccessfully)
                    {
                        st.Result?.Close();
                    }
                    if (entryStream != null)
                    {
                        entryStream.Close();
                    }
                    else if (entryTask is Task<Stream> et && et.IsCompletedSuccessfully)
                    {
                        et.Result?.Close();
                    }
                }
            }
            return ".";
        }

        /// <summary>実況ストリーム(避難所)</summary>
        static async Task<string> GetRefugeStreamAsync(string webSocketUrl, BlockingCollection<string> commands, StreamMixingInfo mixingInfo, CancellationToken ct, bool suppressXRefuge = false, bool useCacheAuthentication = false)
        {
            // メソッド実装にあたり特に https://github.com/tsukumijima/TVRemotePlus および https://github.com/asannou/namami を参考にした。

            if (!webSocketUrl.StartsWith("wss://", StringComparison.Ordinal) && !webSocketUrl.StartsWith("ws://", StringComparison.Ordinal))
            {
                return "!";
            }

            void AddPostResult(int status) => ResponseLines.Add("-<chat_result status=\"" + status + "\"" +
                (suppressXRefuge ? "" : " x_refuge=\"1\"") + " />");

            // NX-Jikkyoかどうか。chatタグの形式を微妙に変えるだけなので判定はラフ
            bool isNxJikkyo = webSocketUrl.IndexOf("nx-jikkyo", StringComparison.Ordinal) >= 0;
            // 転送コメント除去のためx_roomで通知されたthread_idを保存する
            string refugeThreadId = null;

            using (var watchSession = new ClientWebSocket())
            using (var commentSession = new ClientWebSocket())
            using (var closeCts = new CancellationTokenSource())
            using (var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, closeCts.Token))
            {
                Task pollingTask = null;
                Task<WebSocketReceiveResult> watchRecvTask = null;
                Task<WebSocketReceiveResult> commentRecvTask = null;
                try
                {
                    // Frameworkはここで例外になる
                    watchSession.Options.SetRequestHeader("User-Agent", Settings.Instance.useragent ?? UserAgent);
                    commentSession.Options.SetRequestHeader("User-Agent", Settings.Instance.useragent ?? UserAgent);
                    commentSession.Options.AddSubProtocol("msg.nicovideo.jp#json");
                    // 視聴セッションに接続
                    await DoWebSocketAction(async ct => await watchSession.ConnectAsync(new Uri(webSocketUrl), WebSocketInvoker, ct), ct);
                    {
                        string commentable = Settings.Instance.cache_commentable ? "true" : "false";
                        // Only explicitly routed cache connections may receive login
                        // credentials, and only when posting is enabled. Ordinary
                        // R1/R2 refuge connections never receive the Niconico cookie.
                        string cookieProperty = useCacheAuthentication && Settings.Instance.cache_commentable ?
                            ",\"cookie\":\"" + JsonEncodedText.Encode(Settings.Instance.nicovideo_cookie ?? "").ToString() + "\"" : "";
                        await DoWebSocketAction(async ct => await watchSession.SendAsync(new ArraySegment<byte>(Encoding.UTF8.GetBytes(
                            $"{{\"type\":\"startWatching\",\"data\":{{\"room\":{{\"protocol\":\"webSocket\",\"commentable\":{commentable}}},\"reconnect\":false{cookieProperty}}}}}")),
                            WebSocketMessageType.Text, true, ct), ct);
                    }

                    var vposBaseUnixTime = TimeSpan.Zero;
                    int keepSeatIntervalSec = 0;
                    int keepSeatTick = 0;
                    int commentKeepTick = 0;
                    var watchBuf = new byte[MaxAcceptableWebSocketPayloadSize];
                    int watchCount = 0;
                    var commentBuf = new byte[MaxAcceptableWebSocketPayloadSize];
                    int commentCount = 0;
                    bool commentConnected = false;
                    var serverUnixTime = TimeSpan.Zero;
                    long serverUnixTimeTick = 0;
                    bool wroteFirstChat = false;
                    bool wroteLiveChat = false;

                    var jsWatchSessionPost = new DataContractJsonSerializerWrapper<WatchSessionPost>();
                    var jsWatchSessionResult = new DataContractJsonSerializerWrapper<WatchSessionResult>();
                    var jsWatchSessionResultForError = new DataContractJsonSerializerWrapper<WatchSessionResultForError>();
                    var jsWatchSessionResultForRoom = new DataContractJsonSerializerWrapper<WatchSessionResultForRoom>();
                    var jsWatchSessionResultForSeat = new DataContractJsonSerializerWrapper<WatchSessionResultForSeat>();
                    var jsWatchSessionResultForServerTime = new DataContractJsonSerializerWrapper<WatchSessionResultForServerTime>();
                    var jsCommentSessionResult = new DataContractJsonSerializerWrapper<CommentSessionResult>();

                    bool closed = false;
                    while (!closed)
                    {
                        var gracefulClose = async () =>
                        {
                            if (!closed)
                            {
                                if (commentConnected)
                                {
                                    commentRecvTask = await StreamHelpers.CloseGracefullyAsync(commentSession, commentRecvTask,
                                        TimeSpan.FromSeconds(ClampTimeoutSec(Settings.Instance.web_socket_timeout_sec, WebSocketTimeoutSec)),
                                        TimeSpan.FromSeconds(WebSocketCloseWaitSec), linkedCts.Token);
                                }
                                watchRecvTask = await StreamHelpers.CloseGracefullyAsync(watchSession, watchRecvTask,
                                    TimeSpan.FromSeconds(ClampTimeoutSec(Settings.Instance.web_socket_timeout_sec, WebSocketTimeoutSec)),
                                    TimeSpan.FromSeconds(WebSocketCloseWaitSec), linkedCts.Token);
                                closed = true;
                            }
                        };
                        bool watchReceived = false;
                        bool commentReceived = false;
                        {
                            ct.ThrowIfCancellationRequested();
                            int keepSeatElapsed = ((Environment.TickCount & int.MaxValue) - keepSeatTick) & int.MaxValue;
                            int commentKeepElapsed = ((Environment.TickCount & int.MaxValue) - commentKeepTick) & int.MaxValue;
                            if (keepSeatIntervalSec > 0 && keepSeatElapsed > keepSeatIntervalSec * 1000)
                            {
                                // 座席を維持
                                Trace.WriteLine("keepSeat");
                                await DoWebSocketAction(async ct => await watchSession.SendAsync(new ArraySegment<byte>(Encoding.UTF8.GetBytes(
                                                        "{\"type\":\"keepSeat\"}")), WebSocketMessageType.Text, true, ct), ct);
                                keepSeatTick = Environment.TickCount & int.MaxValue;
                            }
                            else if (commentConnected && commentKeepElapsed > 60000)
                            {
                                // 60秒ごとに接続を維持
                                Trace.WriteLine("commentKeep");
                                await DoWebSocketAction(async ct => await commentSession.SendAsync(new ArraySegment<byte>(new byte[0]), WebSocketMessageType.Text, true, ct), ct);
                                commentKeepTick = Environment.TickCount & int.MaxValue;
                            }

                            pollingTask = pollingTask ?? Task.Delay(200, linkedCts.Token);
                            watchRecvTask = watchRecvTask ?? watchSession.ReceiveAsync(new ArraySegment<byte>(watchBuf, watchCount, watchBuf.Length - watchCount), linkedCts.Token);
                            if (commentConnected)
                            {
                                commentRecvTask = commentRecvTask ?? commentSession.ReceiveAsync(new ArraySegment<byte>(commentBuf, commentCount, commentBuf.Length - commentCount), linkedCts.Token);
                            }
                            Task completedTask = await Task.WhenAny((new Task[] { pollingTask, watchRecvTask, commentRecvTask }).Where(a => a != null));
                            if (completedTask == pollingTask)
                            {
                                // 定期的に入力をチェック
                                await pollingTask;
                                pollingTask = null;
                                string comm;
                                while (commands.TryTake(out comm))
                                {
                                    if (comm.FirstOrDefault() == 'c')
                                    {
                                        // 閉じる
                                        await gracefulClose();
                                        break;
                                    }
                                    string dest_, color_, font_, position_, size_, text_;
                                    bool isAnonymous_;
                                    if (comm.FirstOrDefault() == '+' &&
                                        ParsePostComment(comm.Substring(1), out dest_, out color_, out font_, out isAnonymous_, out position_, out size_, out text_) &&
                                        (dest_ == (suppressXRefuge ? "nico" : "refuge") || !mixingInfo.ignoreUnspecifiedDestinationPost))
                                    {
                                        // コメント投稿
                                        // A cached official connection is still the nico
                                        // destination, not a second refuge destination.
                                        bool destOk = dest_ == null || dest_ == (suppressXRefuge ? "nico" : "refuge");
                                        if (!destOk || vposBaseUnixTime <= TimeSpan.Zero || serverUnixTime < vposBaseUnixTime)
                                        {
                                            // 投稿拒否
                                            AddPostResult(1);
                                        }
                                        else
                                        {
                                            int limitStatus = TryAcquirePostRateLimit(text_);
                                            if (limitStatus != 0)
                                            {
                                                AddPostResult(limitStatus);
                                            }
                                            else
                                            {
                                                // vposは10msec単位。内部時計のずれに影響されないようにサーバ時刻を基準に補正
                                                long elapsedMs = Environment.TickCount64 - serverUnixTimeTick;
                                                int vpos = (int)((serverUnixTime - vposBaseUnixTime).TotalMilliseconds / 10.0) + (int)((elapsedMs > 0 ? elapsedMs : 0) / 10);
                                                var ms = new MemoryStream();
                                                jsWatchSessionPost.WriteValue(ms, new WatchSessionPost()
                                                {
                                                    data = new WatchSessionPostData()
                                                    {
                                                        color = color_,
                                                        font = font_,
                                                        isAnonymous = isAnonymous_ || _postAsAnonymous,
                                                        position = position_,
                                                        size = size_,
                                                        text = text_,
                                                        vpos = vpos
                                                    },
                                                    type = "postComment"
                                                });
                                                byte[] post = ms.ToArray();
                                                Trace.WriteLine(Encoding.UTF8.GetString(post));
                                                await DoWebSocketAction(async ct => await watchSession.SendAsync(new ArraySegment<byte>(post), WebSocketMessageType.Text, true, ct), ct);
                                            }
                                        }
                                    }
                                }
                            }
                            else if (completedTask == watchRecvTask)
                            {
                                WebSocketReceiveResult ret = await watchRecvTask;
                                watchRecvTask = null;
                                if (ret.MessageType != WebSocketMessageType.Text || watchCount + ret.Count > watchBuf.Length || (watchCount + ret.Count == watchBuf.Length && !ret.EndOfMessage))
                                {
                                    // 終了または処理できないフレーム。閉じる
                                    await gracefulClose();
                                }
                                else
                                {
                                    watchCount += ret.Count;
                                    watchReceived = ret.EndOfMessage;
                                }
                            }
                            else
                            {
                                WebSocketReceiveResult ret = await commentRecvTask;
                                commentRecvTask = null;
                                if (ret.MessageType != WebSocketMessageType.Text || commentCount + ret.Count > commentBuf.Length || (commentCount + ret.Count == commentBuf.Length && !ret.EndOfMessage))
                                {
                                    // 終了または処理できないフレーム。閉じる
                                    await gracefulClose();
                                }
                                else
                                {
                                    commentCount += ret.Count;
                                    commentReceived = ret.EndOfMessage;
                                }
                            }
                        }

                        if (watchReceived)
                        {
                            WatchSessionResult message = jsWatchSessionResult.ReadValue(watchBuf, 0, watchCount);
                            switch (message?.type)
                            {
                                case "disconnect":
                                case "reconnect":
                                    Trace.WriteLine(message.type);
                                    // とりあえず再接続要求も切断扱い
                                    await gracefulClose();
                                    break;
                                case "error":
                                    Trace.WriteLine("error");
                                    {
                                        WatchSessionResultError error = jsWatchSessionResultForError.ReadValue(watchBuf, 0, watchCount)?.data;
                                        if (error != null)
                                        {
                                            Trace.WriteLine(Encoding.UTF8.GetString(watchBuf, 0, watchCount));
                                            if (error.code == "INVALID_MESSAGE")
                                            {
                                                AddPostResult(1);
                                            }
                                            else if (error.code == "COMMENT_POST_NOT_ALLOWED")
                                            {
                                                AddPostResult(4);
                                            }
                                        }
                                    }
                                    break;
                                case "ping":
                                    Trace.WriteLine("ping-pong");
                                    await DoWebSocketAction(async ct => await watchSession.SendAsync(new ArraySegment<byte>(Encoding.UTF8.GetBytes(
                                                            "{\"type\":\"pong\"}")), WebSocketMessageType.Text, true, ct), ct);
                                    break;
                                case "postCommentResult":
                                    Trace.WriteLine("postCommentResult");
                                    // コメント投稿に成功
                                    AddPostResult(0);
                                    break;
                                case "room":
                                    Trace.WriteLine("room");
                                    if (!commentConnected)
                                    {
                                        WatchSessionResultRoom room = jsWatchSessionResultForRoom.ReadValue(watchBuf, 0, watchCount)?.data;
                                        if (room != null)
                                        {
                                            // 適当なタグをでっちあげてxmlに変換
                                            ResponseLines.Add(("-<x_room" +
                                                (room.threadId != null ? " thread_id=\"" + HtmlEncodeAmpLtGt(room.threadId, true) + "\"" : "") +
                                                (room.yourPostKey != null ? " your_post_key=\"" + HtmlEncodeAmpLtGt(room.yourPostKey, true) + "\"" : "") +
                                                (!suppressXRefuge ? " refuge=\"1\"" : "") +
                                                " />").Replace("\n", "&#10;").Replace("\r", "&#13;"));
                                            if (room.threadId != null)
                                                refugeThreadId = room.threadId;

                                            if (room.vposBaseTime != null && vposBaseUnixTime <= TimeSpan.Zero)
                                            {
                                                DateTime d;
                                                if (DateTime.TryParse(room.vposBaseTime, CultureInfo.InvariantCulture, out d))
                                                {
                                                    vposBaseUnixTime = d.ToUniversalTime() - new DateTime(1970, 1, 1);
                                                }
                                            }

                                            if (room.threadId != null && room.messageServer != null && room.messageServer.uri != null &&
                                                (room.messageServer.uri.StartsWith("wss://", StringComparison.Ordinal) || room.messageServer.uri.StartsWith("ws://", StringComparison.Ordinal)))
                                            {
                                                var js = new DataContractJsonSerializerWrapper<List<CommentSessionOpen>>();
                                                var ms = new MemoryStream();
                                                js.WriteValue(ms, new List<CommentSessionOpen>()
                                                {
                                                    new CommentSessionOpen() { ping = new ContentContainer() { content = "rs: 0" } },
                                                    new CommentSessionOpen() { ping = new ContentContainer() { content = "ps: 0" } },
                                                    new CommentSessionOpen() { thread = new CommentSessionOpenThread()
                                                    {
                                                        thread = room.threadId,
                                                        threadkey = room.yourPostKey,
                                                        user_id = "guest",
                                                        nicoru = 0, res_from = -10, scores = 1, version = "20061206", with_global = 1
                                                    } },
                                                    new CommentSessionOpen() { ping = new ContentContainer() { content = "pf: 0" } },
                                                    new CommentSessionOpen() { ping = new ContentContainer() { content = "rf: 0" } }
                                                });
                                                // コメントセッションに接続
                                                await DoWebSocketAction(async ct => await commentSession.ConnectAsync(new Uri(room.messageServer.uri), WebSocketInvoker, ct), ct);
                                                await DoWebSocketAction(async ct => await commentSession.SendAsync(new ArraySegment<byte>(ms.ToArray()), WebSocketMessageType.Text, true, ct), ct);
                                                commentConnected = true;
                                                commentKeepTick = Environment.TickCount & int.MaxValue;
                                            }
                                        }
                                    }
                                    break;
                                case "seat":
                                    Trace.WriteLine("seat");
                                    {
                                        WatchSessionResultSeat seat = jsWatchSessionResultForSeat.ReadValue(watchBuf, 0, watchCount)?.data;
                                        if (seat != null)
                                        {
                                            keepSeatIntervalSec = Math.Min((int)(seat.keepIntervalSec ?? 0), 1000);
                                            keepSeatTick = Environment.TickCount & int.MaxValue;
                                        }
                                    }
                                    break;
                                case "serverTime":
                                    Trace.WriteLine("serverTime");
                                    {
                                        WatchSessionResultServerTime serverTime = jsWatchSessionResultForServerTime.ReadValue(watchBuf, 0, watchCount)?.data;
                                        if (serverTime != null && serverTime.currentMs != null)
                                        {
                                            DateTime d;
                                            if (DateTime.TryParse(serverTime.currentMs, CultureInfo.InvariantCulture, out d))
                                            {
                                                serverUnixTime = d.ToUniversalTime() - new DateTime(1970, 1, 1);
                                                serverUnixTimeTick = Environment.TickCount64;
                                                if (suppressXRefuge)
                                                {
                                                    mixingInfo.SetNicovideoServerTime(serverUnixTime, serverUnixTimeTick);
                                                }
                                                else
                                                {
                                                    mixingInfo.SetRefugeServerTime(serverUnixTime, serverUnixTimeTick);
                                                }
                                            }
                                        }
                                    }
                                    break;
                            }
                            watchCount = 0;
                        }

                        if (commentReceived)
                        {
                            // jsonをxmlに変換(もっと賢い方法ありそうだが属性の順序など維持したいので…)
                            CommentSessionResult message = jsCommentSessionResult.ReadValue(commentBuf, 0, commentCount);
                            if (message?.chat != null && serverUnixTime > TimeSpan.Zero)
                            {
                                TimeSpan at = TimeSpan.FromSeconds((long)(message.chat.date ?? 0)) + TimeSpan.FromMicroseconds((long)(message.chat.date_usec ?? 0));

                                if (!wroteLiveChat && at >= serverUnixTime)
                                {
                                    if (wroteFirstChat)
                                    {
                                        // 適当なタグをでっちあげて過去のコメントの出力終了を通知
                                        if (!suppressXRefuge)
                                            ResponseLines.Add("-<x_past_chat_end refuge=\"1\" />");
                                        if (!mixingInfo.dropForwardedChat || suppressXRefuge)
                                        {
                                            // インポートされたコメントにたいする通知も必要
                                            ResponseLines.Add("-<x_past_chat_end />");
                                        }
                                    }
                                    wroteFirstChat = true;
                                    wroteLiveChat = true;
                                }
                                else if (!wroteFirstChat)
                                {
                                    // 適当なタグをでっちあげて過去のコメントの出力開始を通知
                                    if (!suppressXRefuge)
                                        ResponseLines.Add("-<x_past_chat_begin refuge=\"1\" />");
                                    if (!mixingInfo.dropForwardedChat || suppressXRefuge)
                                    {
                                        // インポートされたコメントにたいする通知も必要
                                        ResponseLines.Add("-<x_past_chat_begin />");
                                    }
                                    wroteFirstChat = true;
                                }
                                // 混合時は不整合を避けるため片方のサーバ時刻をdate属性値に使う
                                if (wroteLiveChat && mixingInfo.TryGetMixedTimestamp(isNicovideoSide: suppressXRefuge, out TimeSpan mixedAt))
                                {
                                    at = mixedAt;
                                }
                                // インポートされたコメントを区別する
                                // 旧形式: user_idが"nicolive:"で始まる、新形式(NX-Jikkyo): threadがrefuge自身のthread_idで始まらない
                                // キャッシュサーバー経由の公式ストリーム(suppressXRefuge)は転送元そのものなので判定しない。
                                // room.threadIdはchatStreamID(ch…)だがchatのthreadは実況側のID(jk9_…)で一致しないため、
                                // 判定すると混合時(dropForwardedChat)に公式コメントがすべて捨てられてしまう
                                int userIdPos = message.chat.user_id == null ? -1 :
                                                message.chat.user_id.StartsWith("nicolive:", StringComparison.Ordinal) ? 9 : 0;
                                bool isForwarded = !suppressXRefuge && (userIdPos == 9 ||
                                    (refugeThreadId != null && message.chat.thread != null &&
                                     message.chat.thread != refugeThreadId &&
                                     !message.chat.thread.StartsWith(refugeThreadId + "_", StringComparison.Ordinal)));
                                if (!isForwarded || !mixingInfo.dropForwardedChat)
                                {
                                    ResponseLines.Add(("-<chat" +
                                        (message.chat.thread != null ? " thread=\"" + HtmlEncodeAmpLtGt(message.chat.thread, true) + "\"" : "") +
                                        " no=\"" + (long)(message.chat.no ?? 0) +
                                        "\" vpos=\"" + (long)(message.chat.vpos ?? 0) +
                                        "\" date=\"" + (long)at.TotalSeconds +
                                        "\" date_usec=\"" + (at.Milliseconds * 1000 + at.Microseconds) + "\"" +
                                        (message.chat.mail != null && message.chat.mail.Length > 0 ? " mail=\"" + HtmlEncodeAmpLtGt(message.chat.mail, true) + "\"" : "") +
                                        ((message.chat.yourpost ?? 0) != 0 ? " yourpost=\"" + (long)(message.chat.yourpost ?? 0) + "\"" : "") +
                                        (userIdPos >= 0 ? " user_id=\"" + HtmlEncodeAmpLtGt(message.chat.user_id.Substring(userIdPos), true) + "\"" : "") +
                                        ((message.chat.premium ?? 0) != 0 ? " premium=\"" + (long)(message.chat.premium ?? 0) + "\"" : "") +
                                        ((message.chat.anonymity ?? 0) != 0 ? " anonymity=\"" + (long)(message.chat.anonymity ?? 0) + "\"" : "") +
                                        // NX-Jikkyoは過去ログAPIの形式にする。他はさしあたりx_refuge属性をつける
                                        (isForwarded ? "" : isNxJikkyo ? " nx_jikkyo=\"1\"" : (!suppressXRefuge ? " x_refuge=\"1\"" : "")) +
                                        ">" + HtmlEncodeAmpLtGt(message.chat.content ?? "") + "</chat>").Replace("\n", "&#10;").Replace("\r", "&#13;"));
                                }
                            }
                            if (message?.thread != null)
                            {
                                ResponseLines.Add(("-<thread resultcode=\"" + (long)(message.thread.resultcode ?? 0) + "\"" +
                                    (message.thread.thread != null ? " thread=\"" + HtmlEncodeAmpLtGt(message.thread.thread, true) + "\"" : "") +
                                    " revision=\"" + (long)(message.thread.revision ?? 0) +
                                    "\" server_time=\"" + (long)(message.thread.server_time ?? 0) +
                                    "\" last_res=\"" + (long)(message.thread.last_res ?? 0) + "\"" +
                                    (message.thread.ticket != null ? " ticket=\"" + HtmlEncodeAmpLtGt(message.thread.ticket, true) + "\"" : "") +
                                    (!suppressXRefuge ? " x_refuge=\"1\"" : "") +
                                    ">" + HtmlEncodeAmpLtGt(message.thread.content ?? "") + "</thread>").Replace("\n", "&#10;").Replace("\r", "&#13;"));
                                serverUnixTime = TimeSpan.FromSeconds((long)(message.thread.server_time ?? 0));
                                serverUnixTimeTick = Environment.TickCount64;
                                if (suppressXRefuge)
                                {
                                    mixingInfo.SetNicovideoServerTime(serverUnixTime, serverUnixTimeTick);
                                }
                                else
                                {
                                    mixingInfo.SetRefugeServerTime(serverUnixTime, serverUnixTimeTick);
                                }
                            }
                            commentCount = 0;
                        }
                    }
                }
                catch (Exception e)
                {
                    ct.ThrowIfCancellationRequested();
                    Trace.WriteLine(e.ToString());
                    return "!";
                }
                finally
                {
                    // タスクをすべて回収
                    closeCts.Cancel();
                    try
                    {
                        await Task.WhenAll((new Task[] { pollingTask, watchRecvTask, commentRecvTask }).Where(a => a != null));
                    }
                    catch { }
                }
            }
            return ".";
        }

        static bool ContainsControlChars(string s)
        {
            return s != null && s.Any(c => char.IsControl(c));
        }

        static double ClampTimeoutSec(double value, int defaultSec)
        {
            return (!double.IsFinite(value) || value <= 0) ? defaultSec : Math.Min(Math.Max(value, defaultSec * 0.1), defaultSec * 10.0);
        }

        static async Task<string> HttpClientGetStringAsync(string requestUri, string cookie, CancellationToken ct)
        {
            using (var req = new HttpRequestMessage(HttpMethod.Get, requestUri))
            using (var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                req.Headers.ConnectionClose = true;
                req.Headers.TryAddWithoutValidation("User-Agent", Settings.Instance.useragent ?? UserAgent);
                // Add()だと値に無駄なスペースが挿入されるため
                req.Headers.TryAddWithoutValidation("Accept", "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");
                // ユーザーがブラウザで直接アクセスするようなコンテキスト
                req.Headers.TryAddWithoutValidation("Cache-Control", "no-cache");
                req.Headers.TryAddWithoutValidation("Sec-Fetch-Dest", "document");
                req.Headers.TryAddWithoutValidation("Sec-Fetch-Mode", "navigate");
                req.Headers.TryAddWithoutValidation("Sec-Fetch-Site", "none");
                req.Headers.TryAddWithoutValidation("Sec-Fetch-User", "?1");
                if (!string.IsNullOrEmpty(cookie))
                {
                    req.Headers.TryAddWithoutValidation("Cookie", cookie);
                }
                linkedCts.CancelAfter(TimeSpan.FromSeconds(ClampTimeoutSec(Settings.Instance.http_get_timeout_sec, HttpGetTimeoutSec)));
                using (HttpResponseMessage resp = await HttpClientInstance.SendAsync(req, HttpCompletionOption.ResponseContentRead, linkedCts.Token))
                {
                    resp.EnsureSuccessStatusCode();
                    return await resp.Content.ReadAsStringAsync(linkedCts.Token);
                }
            }
        }

        static string HtmlEncodeAmpLtGt(string s, bool encodeQuot = false)
        {
            s = s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");
            return encodeQuot ? s.Replace("\"", "&quot;") : s;
        }

        static async Task<MemoryStream> ReadProtoBufChunkAsync(Stream s, MemoryStream ms, byte[] buf, CancellationToken ct)
        {
            ms.SetLength(0);
            buf[0] = 255;
            // 可変長整数の終わりまで読む
            int i;
            for (i = 0; i < 5 && buf[0] >= 128 && await s.ReadAsync(buf, 0, 1, ct) > 0; i++)
            {
                ms.WriteByte(buf[0]);
            }
            if (buf[0] >= 128 || (i == 5 && buf[0] >= 0x08))
            {
                // 終端または値が大きすぎる(32bit符号付き整数超過を含む)
                return null;
            }
            ms.Position = 0;
            int len = ProtoBuf.ProtoReader.DirectReadVarintInt32(ms);
            if (len < 0 || len > MaxAcceptableProtoBufChunkSize)
            {
                // 値が大きすぎる
                return null;
            }
            ms.SetLength(0);
            while (len > 0)
            {
                int readLen = await s.ReadAsync(buf, 0, Math.Min(len, buf.Length), ct);
                if (readLen <= 0)
                {
                    // 終端
                    return null;
                }
                ms.Write(buf, 0, readLen);
                len -= readLen;
            }
            ms.Position = 0;
            return ms;
        }

        static async Task DoWebSocketAction(Func<CancellationToken, Task> actionAsync, CancellationToken ct)
        {
            using (var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                linkedCts.CancelAfter(TimeSpan.FromSeconds(ClampTimeoutSec(Settings.Instance.web_socket_timeout_sec, WebSocketTimeoutSec)));
                // タイムアウト時はここでOperationCanceledExceptionなどが飛ぶ
                // TimeoutExceptionあたりに変換したほうが分かりやすいが今のところ不都合はないのでそのまま
                await actionAsync(linkedCts.Token);
            }
        }

        static bool ParsePostComment(string comm, out string dest, out string color, out string font, out bool isAnonymous, out string position, out string size, out string text)
        {
            text = null;
            string mail = "";
            int mailEnd = comm.IndexOf(']');
            if (mailEnd > 0 && comm.FirstOrDefault() == '[')
            {
                mail = " " + comm.Substring(1, mailEnd - 1) + " ";
                // レコードセパレータ->改行
                text = comm.Substring(mailEnd + 1).Replace('\x1e', '\n');
            }
            // mail欄を解釈
            Match m = Regex.Match(mail, " (nico|refuge) ");
            dest = m.Success ? m.Groups[1].Value : null;
            m = Regex.Match(mail, " (white|red|pink|orange|yellow|green|cyan|blue|purple|black|" +
                                  "white2|niconicowhite|red2|truered|pink2|orange2|passionorange|yellow2|madyellow|green2|" +
                                  "elementalgreen|cyan2|blue2|marineblue|purple2|nobleviolet|black2|#[0-9A-Fa-f]{6}) ");
            color = m.Success ? m.Groups[1].Value : null;
            m = Regex.Match(mail, " (defont|mincho|gothic) ");
            font = m.Success ? m.Groups[1].Value : null;
            isAnonymous = Regex.IsMatch(mail, " 184 ");
            m = Regex.Match(mail, " (ue|naka|shita) ");
            position = m.Success ? m.Groups[1].Value : null;
            m = Regex.Match(mail, " (big|medium|small) ");
            size = m.Success ? m.Groups[1].Value : null;
            return text != null;
        }
    }
}
