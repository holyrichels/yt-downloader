using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace YoutubeDownloader
{
    public class Item
    {
        public string Id { get; set; }
        public string Title { get; set; }
        public string Meta { get; set; }
        public string Path { get; set; }
        public string Thumb { get; set; }
        public string When { get; set; }
    }

    public class MainForm : Form
    {
        readonly string appDir = AppContext.BaseDirectory;
        readonly string dataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "YTDownloader");
        readonly WebView2 web = new WebView2 { Dock = DockStyle.Fill };
        List<Item> history = new List<Item>();
        string folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        string infoUrl, infoTitle, infoId;
        bool infoPlaylist, busy;

        public MainForm()
        {
            Text = "YTDownloader";
            StartPosition = FormStartPosition.CenterScreen;
            var screen = Screen.PrimaryScreen.WorkingArea;
            ClientSize = new Size(Math.Min(900, screen.Width - 40), screen.Height - 60);
            BackColor = Color.FromArgb(15, 11, 26);
            Controls.Add(web);
            Load += async (s, e) => await Init();
        }

        async Task Init()
        {
            try
            {
                Directory.CreateDirectory(dataDir);
                var env = await CoreWebView2Environment.CreateAsync(null, dataDir);
                await web.EnsureCoreWebView2Async(env);
                web.CoreWebView2.WebMessageReceived += async (s, e) => await OnMessage(e.WebMessageAsJson);
                using (var reader = new StreamReader(typeof(MainForm).Assembly.GetManifestResourceStream("ui.html")))
                    web.NavigateToString(reader.ReadToEnd());
            }
            catch (Exception ex)
            {
                MessageBox.Show("Не удалось запустить интерфейс (нужен WebView2 Runtime): " + ex.Message);
            }
        }

        void Post(object o) => web.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(o));
        void Status(string text, bool error = false) => Post(new { type = "status", text, error });
        void SendHistory() => Post(new { type = "history", items = history });
        string HistoryFile => Path.Combine(dataDir, "history.json");

        void SaveHistory()
        {
            File.WriteAllText(HistoryFile, JsonSerializer.Serialize(history));
            SendHistory();
        }

        async Task OnMessage(string json)
        {
            try
            {
                using var doc = JsonDocument.Parse(json);
                var m = doc.RootElement;
                string cmd = StrOf(m, "cmd");
                var item = history.FirstOrDefault(x => x.Id == StrOf(m, "id"));

                if (cmd == "ready")
                {
                    if (File.Exists(HistoryFile)) history = JsonSerializer.Deserialize<List<Item>>(File.ReadAllText(HistoryFile));
                    Post(new { type = "folder", path = folder });
                    string art = Path.Combine(appDir, "art.png");
                    if (File.Exists(art)) Post(new { type = "art", src = "data:image/png;base64," + Convert.ToBase64String(File.ReadAllBytes(art)) });
                    SendHistory();
                }
                else if (cmd == "folder")
                {
                    using var dlg = new FolderBrowserDialog { SelectedPath = folder };
                    if (dlg.ShowDialog(this) == DialogResult.OK) folder = dlg.SelectedPath;
                    Post(new { type = "folder", path = folder });
                }
                else if (cmd == "clear") { history.Clear(); SaveHistory(); }
                else if (cmd == "remove" && item != null) { history.Remove(item); SaveHistory(); }
                else if ((cmd == "play" || cmd == "open") && item != null)
                {
                    string target = cmd == "open" && File.Exists(item.Path) ? Path.GetDirectoryName(item.Path) : item.Path;
                    if (File.Exists(target) || Directory.Exists(target))
                        Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
                    else Status("Файл не найден: возможно, его переместили.", true);
                }
                else if ((cmd == "check" || cmd == "download") && !busy)
                {
                    string url = StrOf(m, "url") ?? "";
                    if (!url.StartsWith("http")) { Status("Вставь ссылку на видео или плейлист.", true); return; }
                    busy = true;
                    Post(new { type = "busy", value = true });
                    try
                    {
                        if (url != infoUrl) await Check(url);
                        if (cmd == "download")
                            await Download(url, m.GetProperty("audio").GetBoolean(), m.GetProperty("q").GetInt32(), StrOf(m, "br"));
                    }
                    finally
                    {
                        busy = false;
                        Post(new { type = "busy", value = false });
                    }
                }
            }
            catch (Exception ex) { Status("Ошибка: " + ex.Message, true); }
        }

        async Task<JsonElement> Info(params string[] extra)
        {
            var args = new List<string> { "--dump-single-json", "--no-warnings" };
            args.AddRange(extra);
            var r = await RunYt(args);
            if (r.Code != 0) throw new Exception(LastError(r.Error));
            using var doc = JsonDocument.Parse(r.Output);
            return doc.RootElement.Clone();
        }

        async Task Check(string url)
        {
            Status("Проверяю ссылку...");
            var info = await Info("--flat-playlist", url);
            infoPlaylist = StrOf(info, "_type") == "playlist";
            infoTitle = StrOf(info, "title") ?? "YouTube";
            var video = info;
            if (infoPlaylist)
            {
                var first = info.GetProperty("entries").EnumerateArray().First(x => x.ValueKind == JsonValueKind.Object);
                video = await Info("--no-playlist", "https://www.youtube.com/watch?v=" + StrOf(first, "id"));
            }
            infoId = StrOf(video, "id");
            infoUrl = url;
            Post(new { type = "info", url, heights = GetHeights(video) });
            Status((infoPlaylist ? "Плейлист: " : "Видео: ") + infoTitle);
        }

        async Task Download(string url, bool audio, int height, string bitrate)
        {
            string outDir = infoPlaylist ? Path.Combine(folder, CleanName(infoTitle)) : folder;
            Directory.CreateDirectory(outDir);
            var args = new List<string>
            {
                "--no-warnings", "--newline", "--progress",
                "--progress-template", "download:PCT:%(progress._percent_str)s",
                "--print", "after_move:FILE:%(filepath)s",
                "--ffmpeg-location", appDir.TrimEnd('\\'),
                "-o", Path.Combine(outDir, (infoPlaylist ? "%(playlist_index)s - " : "") + "%(title)s.%(ext)s"),
                infoPlaylist ? "--yes-playlist" : "--no-playlist"
            };
            if (audio) args.AddRange(new[] { "-x", "--audio-format", "mp3", "--audio-quality", bitrate + "K" });
            else
            {
                string limit = height > 0 ? "[height<=" + height + "]" : "";
                args.AddRange(new[] { "-f", "bestvideo" + limit + "+bestaudio/best" + limit, "--merge-output-format", "mp4" });
            }
            args.Add(url);

            string file = null;
            Status("Скачиваю...");
            Post(new { type = "progress", value = 0 });
            var r = await RunYt(args, line => BeginInvoke(new Action(() =>
            {
                if (line.StartsWith("FILE:")) file = line.Substring(5);
                var p = Regex.Match(line, @"^PCT:\s*(\d+)");
                if (p.Success) Post(new { type = "progress", value = int.Parse(p.Groups[1].Value) });
            })));
            await Task.Yield();
            if (r.Code != 0) { Status(LastError(r.Error), true); return; }

            string path = infoPlaylist ? outDir : file ?? outDir;
            string size = File.Exists(path) ? " • " + (new FileInfo(path).Length / 1048576.0).ToString("0.0") + " МБ" : "";
            history.Insert(0, new Item
            {
                Id = Guid.NewGuid().ToString(),
                Title = infoTitle,
                Meta = (audio ? "MP3" : (height > 0 ? height + "p" : "Лучшее") + " • MP4") + size,
                Path = path,
                Thumb = "https://i.ytimg.com/vi/" + infoId + "/mqdefault.jpg",
                When = DateTime.Now.ToString("dd.MM HH:mm")
            });
            SaveHistory();
            Post(new { type = "progress", value = 100 });
            Status("Готово! Сохранено в: " + outDir);
        }

        static List<int> GetHeights(JsonElement info)
        {
            var set = new SortedSet<int>();
            if (info.TryGetProperty("formats", out var formats))
            {
                foreach (var f in formats.EnumerateArray())
                {
                    if (f.TryGetProperty("height", out var h) && h.ValueKind == JsonValueKind.Number &&
                        f.TryGetProperty("vcodec", out var vc) && vc.ValueKind == JsonValueKind.String &&
                        vc.GetString() != "none")
                    {
                        set.Add(h.GetInt32());
                    }
                }
            }
            return set.OrderByDescending(x => x).ToList();
        }

        // ---------- запуск yt-dlp с куками при необходимости ----------
        async Task<(int Code, string Output, string Error)> RunYt(
            IEnumerable<string> args, Action<string> onLine = null)
        {
            var list = args.ToList();
            list.InsertRange(0, new[] { "--encoding", "utf-8", "--ignore-config" });
            string deno = Path.Combine(appDir, "deno.exe");
            if (File.Exists(deno)) list.InsertRange(0, new[] { "--js-runtimes", "deno:" + deno });
            var r = await RunTool("yt-dlp.exe", list, onLine);
            if (r.Code == 0 || !NeedsLogin(r.Error)) return r;

            // YouTube требует вход: пробуем куки из браузеров по очереди
            foreach (var browser in new[] { "firefox", "edge", "chrome" })
            {
                var withCookies = new List<string> { "--cookies-from-browser", browser };
                withCookies.AddRange(list);
                var r2 = await RunTool("yt-dlp.exe", withCookies, onLine);
                if (r2.Code == 0) return r2;
            }
            return r;
        }

        static bool NeedsLogin(string err)
        {
            return err != null && (err.Contains("not a bot") || err.Contains("Sign in"));
        }

        // ---------- запуск процесса ----------
        async Task<(int Code, string Output, string Error)> RunTool(
            string exe, IEnumerable<string> args, Action<string> onLine = null)
        {
            var psi = new ProcessStartInfo(Path.Combine(appDir, exe))
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            foreach (var a in args) psi.ArgumentList.Add(a);

            var outSb = new StringBuilder();
            var errSb = new StringBuilder();

            using (var p = new Process { StartInfo = psi })
            {
                p.OutputDataReceived += (s, e) =>
                {
                    if (e.Data == null) return;
                    outSb.AppendLine(e.Data);
                    onLine?.Invoke(e.Data);
                };
                p.ErrorDataReceived += (s, e) =>
                {
                    if (e.Data != null) errSb.AppendLine(e.Data);
                };

                p.Start();
                p.BeginOutputReadLine();
                p.BeginErrorReadLine();

                await Task.Run(() => p.WaitForExit());

                return (p.ExitCode, outSb.ToString(), errSb.ToString());
            }
        }

        static string StrOf(JsonElement e, string name) =>
            e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

        static string LastError(string text)
        {
            var lines = (text ?? "").Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
            return lines.LastOrDefault(l => l.StartsWith("ERROR")) ?? lines.LastOrDefault() ?? "неизвестная ошибка";
        }

        static string CleanName(string name)
        {
            string s = Regex.Replace(name, @"[\\/:*?""<>|]+", "_").Trim(' ', '.');
            return s.Length > 0 ? s : "playlist";
        }
    }
}
