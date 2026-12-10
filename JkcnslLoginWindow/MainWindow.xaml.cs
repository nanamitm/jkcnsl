using Microsoft.Web.WebView2.Core;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows;

namespace JkcnslLoginWindow
{
    /// <summary>
    /// Interaction logic for MainWindow.xaml
    /// </summary>
    public partial class MainWindow : Window
    {
        const string GetCookiesUri = "https://live.nicovideo.jp/";
        const string NicovideoDomain = ".nicovideo.jp";
        static readonly Regex SaveCookieNamePattern = new Regex(@"^(?:nicosid|user_session|user_session_secure)$");
        static readonly Regex SaveCookieValuePattern = new Regex(@"^[^\0-\x1f\x7f "",;\\]*$");
        static readonly string BaseDir = Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory;
        readonly string JkcnslPath = Path.Combine(BaseDir, "jkcnsl.exe");
        readonly string WebView2DataPath = Path.Combine(BaseDir, "JkcnslLoginWindowData");
        string settingUserAgent = null;
        string settingNicovideoCookie = "";
        bool jkcnslAvailable = false;
        bool webView2Ready = false;
        bool isSaving = false;
        bool isClosing = false;
        bool isClosingPromptActive = false;
        bool canClose = false;

        public MainWindow()
        {
            InitializeComponent();
            button_save.IsEnabled = false;

            try
            {
                using (Process process = Process.Start(new ProcessStartInfo
                {
                    FileName = JkcnslPath,
                    Arguments = "-c S",
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    UseShellExecute = false,
                }))
                {
                    if (process != null)
                    {
                        string result = process.StandardOutput.ReadToEnd();
                        if (process.WaitForExit(10000) && process.ExitCode == 0)
                        {
                            Match m = Regex.Match(result, "^useragent ([^\n\r]*)", RegexOptions.Multiline);
                            if (m.Success)
                            {
                                settingUserAgent = m.Groups[1].Value;
                            }
                            m = Regex.Match(result, "^nicovideo_cookie ([^\n\r]*)", RegexOptions.Multiline);
                            if (m.Success)
                            {
                                settingNicovideoCookie = NormalizeCookieString(m.Groups[1].Value);
                            }
                            jkcnslAvailable = true;
                        }
                        else if (!process.HasExited)
                        {
                            try { process.Kill(); } catch { }
                        }
                    }
                }
            }
            catch
            {
                // jkcnslの設定を取得できなかったので保存機能は無効にする
                jkcnslAvailable = false;
            }

            webView2.NavigationCompleted += (sender, e) =>
            {
                if (webView2.Source != null)
                {
                    textBox_uri.Text = webView2.Source.ToString();
                }
            };
            textBox_uri.Text = App.HomeUri;
        }

        static string SanitizeUserAgent(string ua)
        {
            if (string.IsNullOrEmpty(ua))
            {
                return "";
            }
            return new string(ua.Where(c => !char.IsControl(c)).ToArray());
        }

        static string NormalizeCookieString(string rawCookie)
        {
            if (string.IsNullOrEmpty(rawCookie))
            {
                return "";
            }
            var map = new SortedDictionary<string, string>(StringComparer.Ordinal);
            foreach (string keyValue in rawCookie.Split(';'))
            {
                int index = keyValue.IndexOf('=');
                if (index > 0)
                {
                    string key = keyValue.Substring(0, index).Trim();
                    string value = keyValue.Substring(index + 1).Trim();
                    if (SaveCookieNamePattern.IsMatch(key) && SaveCookieValuePattern.IsMatch(value))
                    {
                        map[key] = value;
                    }
                }
            }
            return string.Join("; ", map.Select(kv => kv.Key + "=" + kv.Value));
        }

        async void Window_Loaded(object sender, RoutedEventArgs e)
        {
            try
            {
                await webView2.EnsureCoreWebView2Async(await CoreWebView2Environment.CreateAsync(null, WebView2DataPath));
                if (isClosing || webView2.CoreWebView2 == null)
                {
                    return;
                }
                textBox_userAgent.Text = settingUserAgent ?? webView2.CoreWebView2.Settings.UserAgent;

                // パスワード情報以外クリア
                await webView2.CoreWebView2.Profile.ClearBrowsingDataAsync(
                    (!App.DeleteBrowserDataOnExit && !App.ResetBrowserSiteData ? CoreWebView2BrowsingDataKinds.AllDomStorage : CoreWebView2BrowsingDataKinds.AllSite) |
                    CoreWebView2BrowsingDataKinds.DiskCache |
                    CoreWebView2BrowsingDataKinds.DownloadHistory |
                    CoreWebView2BrowsingDataKinds.GeneralAutofill |
                    CoreWebView2BrowsingDataKinds.BrowsingHistory |
                    CoreWebView2BrowsingDataKinds.Settings);
                if (isClosing || webView2.CoreWebView2 == null)
                {
                    return;
                }
                webView2.CoreWebView2.Profile.IsPasswordAutosaveEnabled = !App.DeleteBrowserDataOnExit && !App.DisablePasswordAutosave;

                // 保存対象のCookieのみクリア
                foreach (CoreWebView2Cookie item in await webView2.CoreWebView2.CookieManager.GetCookiesAsync(GetCookiesUri))
                {
                    if (isClosing || webView2.CoreWebView2 == null)
                    {
                        return;
                    }
                    if (SaveCookieNamePattern.IsMatch(item.Name))
                    {
                        webView2.CoreWebView2.CookieManager.DeleteCookie(item);
                    }
                }
                if (!string.IsNullOrEmpty(settingNicovideoCookie))
                {
                    // jkcnslのCookie情報をリストア
                    foreach (string keyValue in settingNicovideoCookie.Split(';'))
                    {
                        int index = keyValue.IndexOf('=');
                        if (index > 0)
                        {
                            string key = keyValue.Substring(0, index).Trim();
                            string value = keyValue.Substring(index + 1).Trim();
                            if (SaveCookieNamePattern.IsMatch(key) && SaveCookieValuePattern.IsMatch(value))
                            {
                                try
                                {
                                    CoreWebView2Cookie cookie = webView2.CoreWebView2.CookieManager.CreateCookie(key, value, NicovideoDomain, "/");
                                    cookie.IsSecure = true;
                                    cookie.IsHttpOnly = key == "user_session" || key == "user_session_secure";
                                    webView2.CoreWebView2.CookieManager.AddOrUpdateCookie(cookie);
                                }
                                catch { }
                            }
                        }
                    }
                }
                webView2Ready = true;
                button_save.IsEnabled = jkcnslAvailable;
                Button_navigate_Click(sender, e);
            }
            catch (Exception ex)
            {
                if (!isClosing)
                {
                    MessageBox.Show("WebView2の初期化に失敗しました。\n" + ex.Message, "エラー", MessageBoxButton.OK, MessageBoxImage.Error);
                }
            }
        }

        void Button_navigate_Click(object sender, RoutedEventArgs e)
        {
            if (!webView2Ready || webView2.CoreWebView2 == null)
            {
                return;
            }
            string ua = SanitizeUserAgent(textBox_userAgent.Text);
            if (ua != textBox_userAgent.Text)
            {
                textBox_userAgent.Text = ua;
            }
            if (!Uri.TryCreate(textBox_uri.Text, UriKind.Absolute, out Uri parsed) ||
                (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps))
            {
                MessageBox.Show("http:// または https:// で始まる有効なURLを入力してください。", "エラー", MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }
            try
            {
                if (!string.IsNullOrEmpty(ua))
                {
                    webView2.CoreWebView2.Settings.UserAgent = ua;
                }
                webView2.CoreWebView2.Navigate(parsed.AbsoluteUri);
            }
            catch (Exception ex)
            {
                MessageBox.Show("移動に失敗しました。\n" + ex.Message, "エラー", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        async Task<string> GetSaveCookie()
        {
            if (!webView2Ready || webView2.CoreWebView2 == null)
            {
                return "";
            }
            List<CoreWebView2Cookie> cookies = await webView2.CoreWebView2.CookieManager.GetCookiesAsync(GetCookiesUri);
            var selected = new SortedDictionary<string, CoreWebView2Cookie>(StringComparer.Ordinal);
            foreach (CoreWebView2Cookie item in cookies)
            {
                if (!SaveCookieNamePattern.IsMatch(item.Name) || !SaveCookieValuePattern.IsMatch(item.Value))
                {
                    continue;
                }
                if (!selected.TryGetValue(item.Name, out CoreWebView2Cookie existing) ||
                    (string.Equals(item.Domain, NicovideoDomain, StringComparison.OrdinalIgnoreCase) && item.Path == "/" &&
                     !(string.Equals(existing.Domain, NicovideoDomain, StringComparison.OrdinalIgnoreCase) && existing.Path == "/")))
                {
                    selected[item.Name] = item;
                }
            }
            return string.Join("; ", selected.Select(kv => kv.Key + "=" + kv.Value.Value));
        }

        async Task<bool> SaveCookie()
        {
            if (!jkcnslAvailable || !webView2Ready || isSaving)
            {
                return false;
            }
            isSaving = true;
            button_save.IsEnabled = false;
            try
            {
                string ua = SanitizeUserAgent(textBox_userAgent.Text);
                if (ua != textBox_userAgent.Text)
                {
                    textBox_userAgent.Text = ua;
                }
                string cookie = await GetSaveCookie();
                bool saveUa = (settingUserAgent ?? "") != ua;
                bool saveCookie = settingNicovideoCookie != cookie;

                for (int i = 0; i < 2; i++)
                {
                    if ((i == 0 && !saveUa) || (i == 1 && !saveCookie))
                    {
                        continue;
                    }
                    string command = i == 0
                        ? (string.IsNullOrEmpty(ua) ? "Suseragent" : "Suseragent " + ua)
                        : (string.IsNullOrEmpty(cookie) ? "Snicovideo_cookie" : "Snicovideo_cookie " + cookie);

                    bool failed = true;
                    Exception error = null;
                    await Task.Run(() =>
                    {
                        try
                        {
                            using (Process process = Process.Start(new ProcessStartInfo
                            {
                                FileName = JkcnslPath,
                                CreateNoWindow = true,
                                RedirectStandardInput = true,
                                RedirectStandardOutput = true,
                                StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                                StandardOutputEncoding = Encoding.UTF8,
                                UseShellExecute = false,
                            }))
                            {
                                if (process != null)
                                {
                                    process.StandardInput.AutoFlush = true;
                                    process.StandardInput.WriteLine(command);
                                    failed = !(process.StandardOutput.ReadLine() ?? "").StartsWith('.');
                                    try
                                    {
                                        process.StandardInput.WriteLine("q");
                                        process.StandardOutput.ReadToEnd();
                                    }
                                    catch (IOException)
                                    {
                                        // 保存成功後の終了時パイプエラーは無視する
                                    }
                                    if (!process.WaitForExit(15000))
                                    {
                                        try { process.Kill(); } catch { }
                                    }
                                }
                            }
                        }
                        catch (Exception ex)
                        {
                            error = ex;
                        }
                    });
                    if (error != null)
                    {
                        MessageBox.Show(error.ToString(), "Error", MessageBoxButton.OK, MessageBoxImage.Error);
                        if (failed)
                        {
                            return false;
                        }
                    }
                    if (failed)
                    {
                        MessageBox.Show((i == 0 ? "\"useragent\"" : "\"nicovideo_cookie\"") + "をjkcnslに保存できませんでした", "エラー", MessageBoxButton.OK, MessageBoxImage.Error);
                        return false;
                    }
                    if (i == 0)
                    {
                        settingUserAgent = string.IsNullOrEmpty(ua) ? null : ua;
                    }
                    else
                    {
                        settingNicovideoCookie = cookie;
                    }
                }
                return true;
            }
            finally
            {
                isSaving = false;
                button_save.IsEnabled = jkcnslAvailable && webView2Ready && !isClosing;
            }
        }

        async void Button_copy_Click(object sender, RoutedEventArgs e)
        {
            if (!webView2Ready)
            {
                return;
            }
            try
            {
                string cookie = await GetSaveCookie();
                Clipboard.SetText(cookie);
            }
            catch (ExternalException ex)
            {
                MessageBox.Show("クリップボードへのコピーに失敗しました。\n" + ex.Message, "エラー", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            catch (Exception ex)
            {
                MessageBox.Show(ex.Message, "エラー", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        async void button_save_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                await SaveCookie();
            }
            catch (Exception ex)
            {
                MessageBox.Show(ex.Message, "エラー", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        async Task CleanupBrowserDataAsync()
        {
            if (App.DeleteBrowserDataOnExit)
            {
                // 掃除
                webView2.Dispose();
                for (int i = 0; i < 10; i++)
                {
                    try
                    {
                        Directory.Delete(WebView2DataPath, true);
                        break;
                    }
                    catch (DirectoryNotFoundException)
                    {
                        break;
                    }
                    catch
                    {
                        await Task.Delay(1000);
                    }
                }
            }
        }

        async void Window_Closing(object sender, System.ComponentModel.CancelEventArgs e)
        {
            if (canClose)
            {
                return;
            }
            if (isClosingPromptActive)
            {
                e.Cancel = true;
                return;
            }

            // 保存不可かつ終了時削除も不要な場合はそのまま閉じる(同期Close()呼び出しを避ける)
            if ((!jkcnslAvailable || !webView2Ready) && !App.DeleteBrowserDataOnExit)
            {
                isClosing = true;
                canClose = true;
                return;
            }

            e.Cancel = true;
            isClosingPromptActive = true;
            try
            {
                bool shouldClose = true;
                if (jkcnslAvailable && webView2Ready)
                {
                    string ua = SanitizeUserAgent(textBox_userAgent.Text);
                    string currentCookie = await GetSaveCookie();
                    if ((settingUserAgent ?? "") != ua || settingNicovideoCookie != currentCookie)
                    {
                        MessageBoxResult result = MessageBox.Show("現在の情報をjkcnslに保存しますか?", "確認", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
                        if (result == MessageBoxResult.Cancel)
                        {
                            shouldClose = false;
                        }
                        else if (result == MessageBoxResult.Yes)
                        {
                            shouldClose = await SaveCookie();
                        }
                    }
                }

                if (shouldClose)
                {
                    isClosing = true;
                    await CleanupBrowserDataAsync();
                    canClose = true;
                    _ = Dispatcher.BeginInvoke(new Action(Close));
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show(ex.Message, "エラー", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                if (!canClose)
                {
                    isClosingPromptActive = false;
                }
            }
        }
    }
}
