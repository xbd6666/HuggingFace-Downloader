using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;

[DataContract]
public sealed class Spec
{
    [DataMember]
    public string Name, Hash;
    [DataMember]
    public long Size;
}
[DataContract]
public sealed partial class Job
{
    [DataMember]
    public string Kind, Repo, Rev, Root, State = "待下载", Error = "";
    [DataMember]
    public List<Spec> Files = new List<Spec>();
    [DataMember]
    public long Done;
    [DataMember]
    public int Verified;
    internal long Total;
    internal void Validate()
    {
        if (!Hub.ValidRepo(Repo) || !new[] { "models", "datasets", "spaces" }.Contains(Kind) ||
            !Regex.IsMatch(Rev, "^[a-f0-9]{40,64}$") || string.IsNullOrWhiteSpace(Root) ||
            !Regex.IsMatch(Root, @"^[a-zA-Z]:\\") || Root != Path.GetFullPath(Root) || Root.Length > 184 ||
            Root.Length < 3 || Files == null || Files.Count == 0)
            throw new InvalidDataException("请检查任务信息。请使用本地磁盘上的文件夹，并缩短保存路径。");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var dirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in Files)
        {
            Hub.ValidateSpec(f);
            if (!names.Add(f.Name))
                throw new InvalidDataException("Windows 下存在同名文件，请取消勾选其中一个。\n" + f.Name);
            if ((Root.Length + 1 + f.Name.Length) > 243)
                throw new IOException("路径过长，请缩短保存目录或取消选择此文件。\n" + f.Name);
            for (int k = f.Name.IndexOf('/'); k >= 0; k = f.Name.IndexOf('/', k + 1))
                dirs.Add(f.Name.Substring(0, k));
        }
        if (dirs.Overlaps(names))
            throw new InvalidDataException("有文件和文件夹的名称重复，请调整选择。");
        Total = Files.Sum(f => f.Size);
    }
}
[DataContract]
internal sealed class Library
{
    [DataMember]
    internal List<Job> Jobs = new List<Job>();
    [DataMember]
    internal string Folder =
        Directory.Exists(@"E:\") ? @"E:\" : Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
    internal static string Place = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HFPublicDownloader");
    static string FileName
    {
        get {
            return Path.Combine(Place, "tasks.json");
        }
    }
    static DataContractJsonSerializer Codec()
    {
        return new DataContractJsonSerializer(
            typeof(Library), new DataContractJsonSerializerSettings { MaxItemsInObjectGraph = int.MaxValue });
    }
    internal static Library Load()
    {
        foreach (string file in new[] { FileName, FileName + ".bak" })
        {
            if (!File.Exists(file))
                continue;
            try
            {
                Library store;
                using (var s = File.OpenRead(file)) store = (Library)Codec().ReadObject(s);
                foreach (Job j in store.Jobs)
                {
                    j.Validate();
                    if (j.State != "待下载" && j.State != "已完成" && j.State != "失败")
                        j.State = "已暂停";
                }
                return store;
            }
            catch (Exception)
            {
                if (file.EndsWith(".bak") || !File.Exists(FileName + ".bak"))
                    throw new IOException("任务记录读取失败。原有记录未删除，请先备份并检查\n" + Place);
            }
        }
        return new Library();
    }
    internal void Save()
    {
        Directory.CreateDirectory(Place);
        string tmp = FileName + ".new";
        using (var f = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            Codec().WriteObject(f, this);
            f.Flush(true);
        }
        if (File.Exists(FileName))
            File.Replace(tmp, FileName, FileName + ".bak", true);
        else
            File.Move(tmp, FileName);
    }
}

internal sealed class Source
{
    public string Kind = "models", Repo, Rev = "", Selection = "";
    public List<Spec> Files = new List<Spec>();
    public string Title
    {
        get {
            return Repo.Split('/').Last();
        }
    }
}
internal static class Hub
{
    // API 字段由 DataContractJsonSerializer 在反序列化时填充。
#pragma warning disable 0649
    [DataContract]
    class Meta
    {
        [DataMember]
        public string id, sha;
        [DataMember]
        public bool @private;
        [DataMember]
        public object gated;
    }
    [DataContract]
    class Entry
    {
        [DataMember]
        public string path, type, oid;
        [DataMember]
        public long size;
        [DataMember]
        public Large lfs;
    }
    [DataContract]
    class Large
    {
        [DataMember]
        public string oid;
        [DataMember]
        public long size;
    }

#pragma warning restore 0649
    internal static bool IsHost(string h)
    {
        return h == "huggingface.co" || h.EndsWith(".huggingface.co", StringComparison.OrdinalIgnoreCase) ||
               h == "hf.co" || h.EndsWith(".hf.co", StringComparison.OrdinalIgnoreCase) ||
               h.EndsWith(".xethub.com", StringComparison.OrdinalIgnoreCase);
    }
    internal static bool ValidRepo(string id)
    {
        return !string.IsNullOrEmpty(id) && id.Split('/').Length <= 2 &&
               id.Split('/').All(p => Regex.IsMatch(p, @"^[A-Za-z0-9_][a-zA-Z0-9_.-]{0,149}$") &&
                                      !p.Contains(".."));
    }
    static bool View(string text)
    {
        return text == "tree" || text == "blob" || text == "resolve" || text == "raw";
    }
    internal static Source Parse(string text)
    {
        text = text.Trim();
        if (text.StartsWith("huggingface.co/", StringComparison.OrdinalIgnoreCase) ||
            text.StartsWith("hf.co/", StringComparison.OrdinalIgnoreCase))
            text = "https://" + text;
        if (ValidRepo(text) && text.Contains("/"))
            text = "https://huggingface.co/" + text;
        Uri u;
        if (!Uri.TryCreate(text, UriKind.Absolute, out u) || u.Scheme != "https" || !u.IsDefaultPort ||
            u.UserInfo != "" || !new[] { "huggingface.co", "www.huggingface.co", "hf.co" }.Contains(u.Host))
            throw new InvalidDataException("请粘贴 Hugging Face 的公开项目网址或作者名/项目名。");
        var t = u.AbsolutePath.Trim('/').Split('/').Select(Uri.UnescapeDataString).ToList();
        Source s = new Source();
        if (new[] { "models", "datasets", "spaces" }.Contains(t[0]))
        {
            s.Kind = t[0];
            t.RemoveAt(0);
        }
        int n = t.Count >= 2 && !(t.Count >= 3 && View(t[1])) ? 2 : 1;
        s.Repo = string.Join("/", t.Take(n));
        if (!ValidRepo(s.Repo))
            throw new InvalidDataException("没有找到项目名，请检查复制的项目网址。");
        if (t.Count > n)
        {
            if (!View(t[n]) || t.Count < n + 2)
                throw new InvalidDataException("请使用项目首页、文件列表或具体文件的网址。");
            s.Rev = t[n + 1];
            if (s.Rev.Split('/').Any(r => r == "." || r == ".." || r.Length == 0) ||
                s.Rev.Any(char.IsControl))
                throw new InvalidDataException("版本名称无效。");
            s.Selection = string.Join("/", t.Skip(n + 2));
        }
        return s;
    }
    internal static void ValidateSpec(Spec s)
    {
        if (s.Size < 0 || s.Size > 281474976710656L || string.IsNullOrEmpty(s.Hash) ||
            !Regex.IsMatch(s.Hash, @"^(?:[0-9a-f]{40}|[0-9a-f]{64})$"))
            throw new InvalidDataException("缺少可靠的文件校验信息，无法安全下载。\n" + s.Name);
        if (string.IsNullOrEmpty(s.Name) ||
            s.Name.Split('/').Any(p => p.Length == 0 || p.Length > 255 || p.EndsWith(".") ||
                                       p.EndsWith(" ") || p.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                                       Regex.IsMatch(p, @"(?i)^(con|prn|aux|nul|com[0-9¹²³]|lpt[0-9¹²³]|" +
                                                        @"conin\$|conout\$|\.hf-parts|\.git)\s*(\.|$)")))
            throw new InvalidDataException("此路径无法安全地保存到 Windows，请取消勾选它。\n" + s.Name);
    }
    static T Get<T>(string url, CancellationToken ct, out string next)
    {
        next = null;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            var u = new Uri(url);
            if (u.Host != "huggingface.co" || u.Scheme != "https" || !u.IsDefaultPort ||
                !u.AbsolutePath.StartsWith("/api/"))
                throw new IOException("项目清单地址无效。");
            var r = (HttpWebRequest)WebRequest.Create(u);
            r.UserAgent = "HF-Public-Desktop/1.0";
            r.Timeout = 25000;
            r.ReadWriteTimeout = 30000;
            r.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;
            using (ct.Register(r.Abort))
            {
                try
                {
                    using (var response = (HttpWebResponse)r.GetResponse())
                    {
                        if (response.ResponseUri.Host != "huggingface.co")
                            throw new IOException("未能获取 Hugging Face 文件清单。");
                        string links = response.Headers["Link"] ?? "";
                        var m = Regex.Match(links, "<([^>]+)>\\s*;\\s*rel=\"?next");
                        if (m.Success)
                            next = new Uri(u, m.Groups[1].Value).AbsoluteUri;
                        using (var input = response.GetResponseStream())
                        {
                            var json = new DataContractJsonSerializer(
                                typeof(T), new DataContractJsonSerializerSettings { MaxItemsInObjectGraph =
                                                                                        int.MaxValue });
                            return (T)json.ReadObject(input);
                        }
                    }
                }
                catch (WebException ex)
                {
                    ct.ThrowIfCancellationRequested();
                    using (var resp = ex.Response as HttpWebResponse)
                    {
                        int code = resp == null ? 0 : (int)resp.StatusCode;
                        if (code == 401 || code == 403)
                            throw new IOException("项目不存在或需要登录。本工具只下载公开且无需授权的项目。");
                        if (code == 404 || code == 400)
                            throw new IOException("未找到项目或版本，请检查网址。");
                        if (code == 429)
                            throw new IOException("请求过于频繁，请稍后重新读取项目。");
                        if (attempt == 2)
                            throw new IOException("暂时无法读取 Hugging Face，请检查网络后重试。" +
                                                  (code == 0 ? "" : " HTTP " + code));
                    }
                }
                catch (SerializationException)
                {
                    throw new IOException("服务器返回的文件清单格式异常，请检查网络后重试。");
                }
            }
            if (ct.WaitHandle.WaitOne((attempt + 1) * 800))
                ct.ThrowIfCancellationRequested();
        }
        throw new IOException("读取项目失败。");
    }
    internal static Source Fetch(string text, CancellationToken ct)
    {
        var s = Parse(text);
        string next;
        string baseUrl = "https://huggingface.co/api/" + s.Kind + "/";
        Meta meta =
            Get<Meta>(baseUrl + s.Repo + (s.Rev == "" ? "" : "/revision/" + Uri.EscapeDataString(s.Rev)) +
                          "?expand=sha&expand=private" + (s.Kind == "spaces" ? "" : "&expand=gated"),
                      ct, out next);
        if (meta.@private || (meta.gated != null && !object.Equals(meta.gated, false)))
            throw new IOException("此项目需要登录或授权，请换用公开项目。");
        if (!ValidRepo(meta.id) || string.IsNullOrEmpty(meta.sha) ||
            !Regex.IsMatch(meta.sha, "^[a-f0-9]{40,64}$"))
            throw new IOException("项目尚无可用版本。");
        s.Repo = meta.id;
        s.Rev = meta.sha;
        next = baseUrl + s.Repo + "/tree/" + s.Rev + "?recursive=true&expand=false";
        var seen = new HashSet<string>();
        while (next != null)
        {
            if (!seen.Add(next))
                throw new IOException("服务器返回了重复的分页链接，请重新读取。");
            var entries = Get<Entry[]>(next, ct, out next);
            foreach (var e in entries)
            {
                ct.ThrowIfCancellationRequested();
                if (e.type != "file")
                    continue;
                if (e.lfs != null && e.size != e.lfs.size)
                    throw new IOException("文件大小不一致，请重新读取。");
                s.Files.Add(
                    new Spec { Name = e.path, Hash = e.lfs == null ? e.oid : e.lfs.oid, Size = e.size });
            }
        }
        if (s.Files.Count == 0)
            throw new IOException("项目中没有可下载的文件。");
        return s;
    }
}
