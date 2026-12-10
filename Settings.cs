using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace jkcnsl
{
    [DataContract]
    class Settings
    {
        [DataMember]
        public string nicovideo_cookie { get; set; }
        [DataMember]
        public string useragent { get; set; }
        [DataMember]
        public double http_get_timeout_sec { get; set; }
        [DataMember]
        public double web_socket_timeout_sec { get; set; }
        [DataMember]
        public string cache_server_url { get; set; }
        [DataMember]
        public bool cache_commentable { get; set; }

        static readonly object _instanceLock = new object();
        static Settings _instance;
        public static Settings Instance
        {
            get
            {
                Settings inst = Volatile.Read(ref _instance);
                if (inst == null)
                {
                    lock (_instanceLock)
                    {
                        inst = _instance;
                        if (inst == null)
                        {
                            inst = new Settings();
                            inst.Load();
                            Volatile.Write(ref _instance, inst);
                        }
                    }
                }
                return inst;
            }
        }

        public static string BaseDirectory { get; set; }

        public void Load()
        {
            Settings settings = null;
            bool loaded = false;
            bool notFound = false;
            for (int retry = 1; retry < 20; retry++)
            {
                try
                {
                    using (var fs = new FileStream(Path.Join(BaseDirectory ?? AppContext.BaseDirectory, "jkcnsl.json"), FileMode.Open, FileAccess.Read))
                    {
                        settings = new DataContractJsonSerializerWrapper<Settings>().ReadValue(fs);
                    }
                    loaded = settings != null;
                    break;
                }
                catch (FileNotFoundException)
                {
                    notFound = true;
                    break;
                }
                catch (DirectoryNotFoundException)
                {
                    notFound = true;
                    break;
                }
                catch (IOException)
                {
                    // 書き込み中など
                    Thread.Sleep(10 * retry);
                }
                catch (Exception e)
                {
                    // 内容が異常など
                    Trace.WriteLine(e.ToString());
                    break;
                }
            }

            if (loaded)
            {
                nicovideo_cookie = UnprotectString(settings.nicovideo_cookie);
                useragent = settings.useragent;
                http_get_timeout_sec = settings.http_get_timeout_sec;
                web_socket_timeout_sec = settings.web_socket_timeout_sec;
                cache_server_url = settings.cache_server_url;
                cache_commentable = settings.cache_commentable;
            }
            else if (notFound)
            {
                nicovideo_cookie = null;
                useragent = null;
                http_get_timeout_sec = 0;
                web_socket_timeout_sec = 0;
                cache_server_url = null;
                cache_commentable = false;
            }
        }

        public void Save()
        {
            var settings = new Settings
            {
                nicovideo_cookie = ProtectString(nicovideo_cookie),
                useragent = useragent,
                http_get_timeout_sec = http_get_timeout_sec,
                web_socket_timeout_sec = web_socket_timeout_sec,
                cache_server_url = cache_server_url,
                cache_commentable = cache_commentable
            };

            string baseDir = BaseDirectory ?? AppContext.BaseDirectory;
            string targetPath = Path.Join(baseDir, "jkcnsl.json");
            DeleteStaleTempFiles(baseDir);
            Exception lastError = null;
            for (int retry = 1; retry < 20; retry++)
            {
                string tmpPath = Path.Join(baseDir, "jkcnsl.json." + Guid.NewGuid().ToString("N") + ".tmp");
                try
                {
                    using (var fs = new FileStream(tmpPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        new DataContractJsonSerializerWrapper<Settings>().WriteValue(fs, settings);
                        fs.Flush(true);
                    }
                    File.Move(tmpPath, targetPath, overwrite: true);
                    return;
                }
                catch (DirectoryNotFoundException)
                {
                    throw;
                }
                // 置き換え先を他のプロセスが開いているとUnauthorizedAccessExceptionになることがあるのでリトライする
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
                {
                    lastError = e;
                    Trace.WriteLine(e.ToString());
                    try { File.Delete(tmpPath); } catch { }
                }
                catch
                {
                    try { File.Delete(tmpPath); } catch { }
                    throw;
                }
                Thread.Sleep(10 * retry);
            }
            throw new IOException("Could not save jkcnsl.json after retrying.", lastError);
        }

        /// <summary>保存中に強制終了されるなどして残った一時ファイルを消す</summary>
        static void DeleteStaleTempFiles(string baseDir)
        {
            try
            {
                DateTime threshold = DateTime.UtcNow - TimeSpan.FromMinutes(10);
                foreach (string path in Directory.EnumerateFiles(baseDir, "jkcnsl.json.*.tmp"))
                {
                    // Save()が作る名前(jkcnsl.json.{32桁の16進数}.tmp)で、保存中のものではないと言えるほど古いものだけ
                    string name = Path.GetFileName(path);
                    if (name.Length == 12 + 32 + 4 && name.Substring(12, 32).All(Uri.IsHexDigit) &&
                        File.GetLastWriteTimeUtc(path) < threshold)
                    {
                        try
                        {
                            File.Delete(path);
                        }
                        catch { }
                    }
                }
            }
            catch { }
        }

        static string ProtectString(string s)
        {
            if (s != null)
            {
                if (OperatingSystem.IsWindows())
                {
                    // DPAPIによる暗号化
                    return Convert.ToHexString(ProtectedData.Protect(Encoding.UTF8.GetBytes(s), null, DataProtectionScope.LocalMachine));
                }
                // 平文のまま
                return s;
            }
            return null;
        }

        static string UnprotectString(string s)
        {
            if (s != null)
            {
                try
                {
                    if (OperatingSystem.IsWindows())
                    {
                        // DPAPIによる復号
                        return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromHexString(s), null, DataProtectionScope.LocalMachine));
                    }
                    return s;
                }
                catch (Exception e)
                {
                    Trace.WriteLine(e.ToString());
                }
            }
            return null;
        }
    }
}
