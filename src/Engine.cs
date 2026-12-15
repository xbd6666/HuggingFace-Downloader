using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Cache;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Security.Cryptography;
using System.Collections.Generic;
using System.Text.RegularExpressions;

internal sealed class Pack
{
    internal string Kind, Repo, Revision, Root;
    internal string Host = "https://huggingface.co/";
    internal List<Item> Files = new List<Item>();
    internal string Cache
    {
        get {
            return Path.Combine(Root, ".hf-parts", Revision.Substring(0, 12));
        }
    }
    internal long Total
    {
        get {
            return Files.Sum(f => f.Size);
        }
    }
    internal static Pack From(Job job)
    {
        var p = new Pack { Kind = job.Kind, Repo = job.Repo, Revision = job.Rev, Root = job.Root };
        foreach (Spec spec in job.Files)
            p.Files.Add(new Item(p, spec.Name, spec.Size, spec.Hash));
        return p;
    }
}
internal sealed class Block
{
    internal long Start, Length, Done;
    internal long Position
    {
        get {
            return Start + Done;
        }
    }
    internal int Id;
}
internal sealed class Item
{
    internal Pack Plan;
    internal string Name, Digest, Key;
    internal long Size;
    internal string Target
    {
        get {
            return Path.Combine(Plan.Root, Name.Replace('/', '\\'));
        }
    }
    internal string Part
    {
        get {
            return Path.Combine(Plan.Cache, Key + ".part");
        }
    }
    internal string Journal
    {
        get {
            return Part + ".map";
        }
    }
    internal string Url
    {
        get {
            return Plan.Host + (Plan.Kind == "models" ? "" : Plan.Kind + "/") + Plan.Repo + "/resolve/" +
                   Plan.Revision + "/" + string.Join("/", Name.Split('/').Select(Uri.EscapeDataString));
        }
    }
    internal Block[] Blocks;
    internal volatile bool Complete, Active;
    internal long Saved
    {
        get {
            return Blocks.Sum(b => b.Done);
        }
    }
    internal long OnDisk
    {
        get {
            return File.Exists(Part) ? new FileInfo(Part).Length : 0L;
        }
    }
    internal Item(Pack p, string name, long size, string hash)
    {
        Plan = p;
        Name = name;
        Size = size;
        Digest = hash;
        using (var sha = new SHA256Cng()) Key =
            BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(name + "\n" + hash)))
                .Replace("-", "")
                .Substring(0, 32);
        int n = Math.Max(1, checked((int)((Size + Engine.BlockSize - 1) / Engine.BlockSize)));
        Blocks =
            Enumerable.Range(0, n)
                .Select(i => new Block { Id = i, Start = i * Engine.BlockSize,
                                         Length = Math.Min(Engine.BlockSize, Size - i * Engine.BlockSize) })
                .ToArray();
    }
    internal void LoadMap()
    {
        Complete = false;
        foreach (Block b in Blocks)
            b.Done = 0;
        long end = OnDisk;
        if (end > Size)
            throw new IOException("缓存文件超出预期大小，请检查 " + Part);
        if (end == 0 || !File.Exists(Journal))
            return;
        foreach (string line in File.ReadLines(Journal))
        {
            int id;
            long count, offset;
            string[] f = line.Split(' ');
            if (f.Length != 3 || !int.TryParse(f[0], out id) || id < 0 || id >= Blocks.Length ||
                !long.TryParse(f[1], out count) || !long.TryParse(f[2], out offset))
                continue;
            Block b = Blocks[id];
            if (count > b.Done && count <= b.Length && b.Start + count == offset && offset <= end)
                b.Done = count;
        }
    }
    // 数据刷入磁盘后再记录分段进度。突然断电时只需重取尚未提交的尾部。
    internal void Save(Block b, FileStream file)
    {
        file.Flush(true);
        lock (this)
        {
            using (FileStream fs = new FileStream(Journal, FileMode.Append, FileAccess.Write, FileShare.Read))
            {
                byte[] line = Encoding.ASCII.GetBytes("\n" + b.Id + " " + b.Done + " " + b.Position + "\n");
                fs.Write(line, 0, line.Length);
                fs.Flush(true);
            }
        }
    }
    internal void DiscardBadCache()
    {
        File.Delete(Journal);
        using (FileStream f = new FileStream(Part, FileMode.Truncate, FileAccess.Write)) f.Flush(true);
        foreach (Block b in Blocks)
            b.Done = 0;
    }
}
internal sealed class TransmissionError : Exception
{
    internal int Delay;
    internal TransmissionError(string message, int delay = 0) : base(message)
    {
        Delay = delay;
    }
}
internal sealed class Engine
{
    internal const long MiB = 1024L * 1024L;
    internal const long BlockSize = 256L * MiB;
    internal const int Threads = 6;
    internal readonly Pack Plan;
    internal long Done, Received, CheckPos, CheckTotal;
    internal int Verified;
    internal volatile string Phase = "准备中", Detail = "正在读取文件清单", Hint = "";
    internal volatile bool Checking;
    readonly HashSet<Item> active = new HashSet<Item>();
    internal string CurrentFiles
    {
        get {
            lock (active)
            {
                if (active.Count == 0)
                    return Detail;
                return active.Count == 1 ? active.First().Name
                                         : "正在处理 " + active.Count + " 个文件  ·  " +
                                               string.Join("、", active.Select(i => i.Name));
            }
        }
    }
    internal Action<string> Note = delegate(string s) {};
    internal Engine(Pack plan)
    {
        Plan = plan;
    }
    internal static void Configure()
    {
        ServicePointManager.DefaultConnectionLimit = 24;
        ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;
        ServicePointManager.Expect100Continue = false;
        ServicePointManager.UseNagleAlgorithm = false;
        int wt, io;
        ThreadPool.GetMinThreads(out wt, out io);
        ThreadPool.SetMinThreads(Math.Max(wt, 12), io);
    }
    static void RequireSpace(string path, long bytes)
    {
        DriveInfo d = new DriveInfo(Path.GetPathRoot(path));
        if (!d.IsReady)
            throw new IOException("未找到可用的 " + d.Name + " 盘。请连接磁盘再重试。");

        long free = d.AvailableFreeSpace;
        if (bytes > 0 && free < bytes + Math.Min(128 * MiB, bytes / 100 + MiB))
            throw new IOException(
                string.Format("空间不足，还需 {0:0.00} GiB，当前可用 {1:0.00} GiB。请为磁盘预留一些余量。",
                              bytes / (1024.0 * MiB), free / (1024.0 * MiB)));
    }
    static void SafeDir(string path)
    {
        DirectoryInfo dir = new DirectoryInfo(path);
        for (DirectoryInfo d = dir; d != null; d = d.Parent)
            if (d.Exists && (d.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("保存路径含有目录链接，请检查 " + d.FullName);
        Directory.CreateDirectory(path);
    }
    // LFS 用文件内容的 SHA-256，普通 Git 文件在计算 SHA-1 时还需加上对象头。
    internal bool Matches(Item item, string path, CancellationToken ct, bool report)
    {
        if (new FileInfo(path).Length != item.Size)
            return false;
        if (report)
        {
            Interlocked.Exchange(ref CheckPos, 0);
            Interlocked.Exchange(ref CheckTotal, item.Size);
            Checking = true;
        }
        try
        {
            using (FileStream fs = new FileStream(
                       path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536,
                       FileOptions.SequentialScan)) using (HashAlgorithm hash =
                                                               item.Digest.Length == 64
                                                                   ? (HashAlgorithm) new SHA256Cng()
                                                                   : new SHA1Cng())
            {
                if (item.Digest.Length == 40)
                {
                    byte[] head = Encoding.ASCII.GetBytes(
                        "blob " + item.Size.ToString(CultureInfo.InvariantCulture) + "\0");
                    hash.TransformBlock(head, 0, head.Length, null, 0);
                }
                byte[] buffer = new byte[(int)Math.Max(1L, Math.Min(item.Size, 1048576L))];
                int n;
                while ((n = fs.Read(buffer, 0, buffer.Length)) > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    hash.TransformBlock(buffer, 0, n, null, 0);
                    if (report)
                        Interlocked.Add(ref CheckPos, n);
                }
                hash.TransformFinalBlock(buffer, 0, 0);
                return string.Equals(BitConverter.ToString(hash.Hash).Replace("-", ""), item.Digest,
                                     StringComparison.OrdinalIgnoreCase);
            }
        }
        finally
        {
            if (report)
                Checking = false;
        }
    }

    // CDN 签名可能过期。重试时从固定的仓库版本重新获取下载地址。
    internal static void Request(Item item, long start, long end, bool ranged, bool headersOnly,
                                 CancellationToken ct, Action<HttpWebResponse> consume)
    {
        Uri url = new Uri(item.Url);
        for (int hop = 0; hop < 8; hop++)
        {
            ct.ThrowIfCancellationRequested();
            if (url.Scheme != "https" || !url.IsDefaultPort || url.UserInfo != "" || !Hub.IsHost(url.Host))
                throw new InvalidDataException("下载地址必须使用 HTTPS。");
            HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
            req.Timeout = 30000;
            req.ReadWriteTimeout = 45000;
            req.AllowAutoRedirect = false;
            req.KeepAlive = true;
            req.Method = headersOnly ? "HEAD" : "GET";
            req.UserAgent = "HF-Public-Desktop/1.0";
            req.AutomaticDecompression = DecompressionMethods.None;
            req.Headers[HttpRequestHeader.AcceptEncoding] = "identity";
            req.CachePolicy = new RequestCachePolicy(RequestCacheLevel.NoCacheNoStore);
            if (ranged)
                req.AddRange(start, end);
            using (ct.Register(req.Abort))
            {
                try
                {
                    using (HttpWebResponse res = (HttpWebResponse)req.GetResponse())
                    {
                        int code = (int)res.StatusCode;
                        if (code == 301 || code == 302 || code == 303 || code == 307 || code == 308)
                        {
                            string next = res.Headers["Location"];
                            if (string.IsNullOrEmpty(next))
                                throw new TransmissionError("缺少重定向地址");
                            url = new Uri(url, next);
                            continue;
                        }
                        if (code == 206)
                        {
                            string expected = string.Format(CultureInfo.InvariantCulture, "bytes {0}-{1}/{2}",
                                                            start, end, item.Size);
                            if (!string.Equals(res.Headers["Content-Range"], expected,
                                               StringComparison.OrdinalIgnoreCase))
                                throw new TransmissionError("服务器返回的分段位置不符");
                        }
                        else if (code != 200 || (start != 0 && item.Blocks.Length != 1) ||
                                 end != item.Size - 1)
                        {
                            throw new TransmissionError("服务器未按请求提供文件分段（HTTP " + code + "）");
                        }
                        long expectedLength = code == 206 ? end - start + 1 : item.Size;
                        if (res.ContentLength >= 0 && res.ContentLength != expectedLength)
                            throw new TransmissionError("服务器返回的分段大小不符");
                        consume(res);
                        return;
                    }
                }
                catch (WebException ex)
                {
                    ct.ThrowIfCancellationRequested();
                    using (HttpWebResponse res = ex.Response as HttpWebResponse)
                    {
                        if (res == null)
                            throw new TransmissionError("网络连接异常（" + ex.Status + "）");
                        int delay = 0;
                        int.TryParse(res.Headers["Retry-After"], out delay);
                        int code = (int)res.StatusCode;
                        if (code == 401 || code == 404 || code == 410 ||
                            (code == 403 && url.Host == "huggingface.co"))
                            throw new IOException("文件不可用或需要授权（HTTP " + code +
                                                  "）。请检查项目和访问权限。");
                        if (code == 429)
                            delay = Math.Max(60, delay);
                        throw new TransmissionError("服务器返回 HTTP " + code, Math.Min(delay, 3600));
                    }
                }
            }
        }
        throw new TransmissionError("重定向次数过多");
    }

    void Transfer(Item item, Block b, CancellationToken ct)
    {
        if (b.Done == b.Length)
            return;
        int failures = 0;
        byte[] buffer = new byte[256 * 1024];
        using (FileStream output = new FileStream(item.Part, FileMode.Open, FileAccess.Write,
                                                  FileShare.ReadWrite, 262144, FileOptions.RandomAccess))
        {
            output.Position = b.Position;
            while (b.Done < b.Length)
            {
                ct.ThrowIfCancellationRequested();
                long before = b.Done, checkpoint = b.Done;
                string error = null;
                int wait = 0;
                try
                {
                    Stopwatch timer = Stopwatch.StartNew();
                    Request(item, b.Position, b.Start + b.Length - 1, b.Done > 0 || item.Blocks.Length > 1,
                            false, ct, delegate(HttpWebResponse res) {
                                // A small Git file may be served whole even after a resume request.
                                if (res.StatusCode == HttpStatusCode.OK && b.Done != 0)
                                {
                                    if (item.Blocks.Length != 1)
                                        throw new TransmissionError("服务器未按请求提供文件分段");
                                    File.Delete(item.Journal);
                                    Interlocked.Add(ref Done, -b.Done);
                                    b.Done = checkpoint = 0;
                                    output.Position = 0;
                                    output.SetLength(0);
                                }
                                using (Stream stream = res.GetResponseStream())
                                {
                                    while (b.Done < b.Length)
                                    {
                                        ct.ThrowIfCancellationRequested();
                                        int n;
                                        try
                                        {
                                            n = stream.Read(buffer, 0,
                                                            (int)Math.Min(buffer.Length, b.Length - b.Done));
                                        }
                                        catch (IOException)
                                        {
                                            throw new TransmissionError("连接中断");
                                        }
                                        if (n <= 0)
                                            throw new TransmissionError("连接提前关闭");
                                        output.Write(buffer, 0, n);
                                        b.Done += n;
                                        Interlocked.Add(ref Done, n);
                                        Interlocked.Add(ref Received, n);
                                        if (timer.ElapsedMilliseconds >= 15000)
                                        {
                                            item.Save(b, output);
                                            checkpoint = b.Done;
                                            timer.Restart();
                                        }
                                    }
                                }
                            });
                }
                catch (TransmissionError ex)
                {
                    error = ex.Message;
                    wait = ex.Delay;
                }
                finally
                {
                    if (b.Done != checkpoint)
                        item.Save(b, output);
                }
                ct.ThrowIfCancellationRequested();
                if (b.Done == b.Length)
                {
                    if (failures > 0)
                        Hint = "";
                    return;
                }
                if (error == null)
                    error = "分段未传完";
                if (b.Done - before >= MiB)
                    failures = 0;
                if (++failures > 12)
                    throw new IOException(item.Name + " 连续重试失败（" + error +
                                          "）。进度已保存，检查网络后可继续。");
                wait = Math.Max(wait, Math.Min(90, 1 << Math.Min(failures, 7)));
                Hint = error + "，" + wait + " 秒后重试  ·  " + failures + "/12";
                Note(Hint);
                if (ct.WaitHandle.WaitOne(wait * 1000))
                    ct.ThrowIfCancellationRequested();
                Hint = "";
            }
        }
    }
    static void Workers<T>(T[] tasks, CancellationToken ct, Action<T, CancellationToken> action)
    {
        using (CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            Exception first = null;
            int cursor = -1;
            try
            {
                // Claim adjacent ranges, avoiding far-ahead NTFS zero filling on large files.
                Parallel.For(
                    0, Math.Min(Threads, tasks.Length),
                    new ParallelOptions { MaxDegreeOfParallelism = Threads, CancellationToken = stop.Token },
                    delegate(int worker) {
                        try
                        {
                            while (!stop.IsCancellationRequested)
                            {
                                int i = Interlocked.Increment(ref cursor);
                                if (i >= tasks.Length)
                                    break;
                                action(tasks[i], stop.Token);
                            }
                        }
                        catch (Exception e)
                        {
                            if (Interlocked.CompareExchange(ref first, e, null) == null)
                                stop.Cancel();
                        }
                    });
            }
            catch (OperationCanceledException)
            {
                if (first == null)
                    throw;
            }
            ct.ThrowIfCancellationRequested();
            if (first != null)
                throw first;
        }
    }
    void Download(Item item, bool single, CancellationToken ct)
    {
        lock (active)
        {
            item.Active = true;
            active.Add(item);
        }
        try
        {
            DownloadOne(item, single, ct);
        }
        finally
        {
            lock (active)
            {
                item.Active = false;
                active.Remove(item);
            }
        }
    }
    void DownloadOne(Item item, bool single, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        SafeDir(Path.GetDirectoryName(item.Target));
        RequireSpace(Plan.Root, Math.Max(0, item.Size - item.OnDisk));
        using (new FileStream(item.Part, FileMode.OpenOrCreate, FileAccess.Write, FileShare.ReadWrite)) {}
        for (int attempt = 0; attempt < 2; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            Detail = item.Name;
            if (single)
            {
                Phase = "正在下载";
                Workers(item.Blocks.Where(b => b.Done != b.Length).ToArray(), ct,
                        (b, token) => Transfer(item, b, token));
                Phase = "正在校验";
                Hint = "";
            }
            else
                Transfer(item, item.Blocks[0], ct);
            ct.ThrowIfCancellationRequested();
            if (Matches(item, item.Part, ct, single))
            {
                File.Move(item.Part, item.Target);
                if (File.Exists(item.Journal))
                    File.Delete(item.Journal);
                item.Complete = true;
                Interlocked.Increment(ref Verified);
                return;
            }
            if (attempt > 0)
            {
                item.DiscardBadCache();
                Interlocked.Add(ref Done, -item.Size);
                throw new InvalidDataException(item.Name + " 两次校验都未通过。请检查磁盘和网络后重试。");
            }
            Hint = "校验未通过，正在重新下载 " + item.Name;
            Note(Hint);
            item.DiscardBadCache();
            Interlocked.Add(ref Done, -item.Size);
        }
    }
    internal void Run(CancellationToken ct)
    {
        Phase = "检查磁盘";
        Detail = Plan.Root;
        Hint = "";
        RequireSpace(Plan.Root, 0);
        if (new DriveInfo(Path.GetPathRoot(Plan.Root)).DriveFormat == "FAT32" &&
            Plan.Files.Any(f => f.Size > 4294967295L))
            throw new IOException("此磁盘为 FAT32，无法存放 4 GiB 及以上的文件。请选择 NTFS 或 exFAT 磁盘。");
        SafeDir(Plan.Root);
        SafeDir(Plan.Cache);
        using (FileStream guard =
                   new FileStream(Path.Combine(Plan.Cache, "active.lock"), FileMode.OpenOrCreate,
                                  FileAccess.ReadWrite, FileShare.None, 4096, FileOptions.DeleteOnClose))
        {
            long need = 0;
            foreach (Item f in Plan.Files)
            {
                ct.ThrowIfCancellationRequested();
                SafeDir(Path.GetDirectoryName(f.Target));
                foreach (string path in new[] { f.Target, f.Part, f.Journal })
                    if (File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                        throw new IOException("文件路径是链接，请检查 " + path);
                f.LoadMap();
                if (File.Exists(f.Target))
                {
                    Phase = "检查已有文件";
                    Detail = f.Name;
                    if (!Matches(f, f.Target, ct, true))
                        throw new IOException("已有同名文件与清单不符，已保留原文件。请先移走它再继续。\r\n" +
                                              f.Target);
                    f.Complete = true;
                    Interlocked.Add(ref Done, f.Size);
                    Interlocked.Increment(ref Verified);
                }
                else
                {
                    need += Math.Max(0, f.Size - f.OnDisk);
                    Interlocked.Add(ref Done, f.Saved);
                }
            }
            RequireSpace(Plan.Root, need);
            Item[] small = Plan.Files.Where(f => !f.Complete && f.Blocks.Length == 1).ToArray();
            if (small.Length > 0)
            {
                Phase = "正在下载";
                Workers(small, ct, (f, token) => Download(f, false, token));
            }
            foreach (Item item in Plan.Files.Where(f => !f.Complete))
                Download(item, true, ct);
            ct.ThrowIfCancellationRequested();
            if (Verified != Plan.Files.Count || Interlocked.Read(ref Done) != Plan.Total)
                throw new InvalidDataException("本次下载尚未完整，请继续下载。");
            Phase = "已完成";
            Detail = "清单中的所有文件都已通过完整性校验。";
            Hint = "";
        }
        // Remove only empty download cache directories. Other snapshots can still have resumable data.
        foreach (string dir in new[] { Plan.Cache, Path.GetDirectoryName(Plan.Cache) })
        {
            try
            {
                Directory.Delete(dir, false);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }
}
