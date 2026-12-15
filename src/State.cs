using System;
using System.IO;
using System.Linq;
using System.Diagnostics;
using System.Threading;
using System.Collections.Generic;
using System.ComponentModel;
using System.Windows;

internal static class Format
{
    internal static string Size(double x)
    {
        if (x < 1024)
            return Math.Max(0, x).ToString("0") + " B";
        int i = 0;
        while (x >= 1024 && i < 4)
        {
            x /= 1024;
            i++;
        }
        return x.ToString(x < 10 ? "0.00" : "0.0") + new[] { " B", " KiB", " MiB", " GiB", " TiB" }[i];
    }
    internal static string Kind(string x)
    {
        return x == "models" ? "模型" : x == "datasets" ? "数据集" : "Space";
    }
    internal static string Left(double n)
    {
        if (n <= 0 || n > 315360000)
            return "—";
        var t = TimeSpan.FromSeconds(n);
        if (t.TotalDays >= 1)
            return t.Days + " 天 " + t.Hours + " 小时";
        if (t.TotalHours >= 1)
            return t.Hours + " 小时 " + t.Minutes + " 分";
        if (t.TotalMinutes >= 1)
            return t.Minutes + " 分 " + t.Seconds + " 秒";
        return Math.Max(t.Seconds, 1) + " 秒";
    }
}
[System.Runtime.Serialization.DataContract]
public class Notify : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler PropertyChanged;
    public void Changed(string name = "")
    {
        var h = PropertyChanged;
        if (h != null)
            h(this, new PropertyChangedEventArgs(name));
    }
}
internal sealed class Node : Notify
{
    internal Node Parent;
    internal Dictionary<string, Node> Children = new Dictionary<string, Node>(StringComparer.Ordinal);
    internal List<Node> Sorted;
    internal Spec File;
    internal long Bytes, SelectedBytes;
    internal int Count, Picked, Depth;
    internal bool Open;
    public string Full { get; set; }
    public string Title { get; set; }
    public string SizeText
    {
        get {
            return Format.Size(Bytes);
        }
    }
    public bool? Check
    {
        get {
            return Picked == 0 ? false : Picked == Count ? true : (bool?)null;
        }
    }
    public Thickness Indent
    {
        get {
            return new Thickness(4 + Depth * 19, 0, 0, 0);
        }
    }
    public string Arrow
    {
        get {
            return Open ? "\uE70D" : "\uE76C";
        }
    }
    public Visibility CanExpand
    {
        get {
            return File == null ? Visibility.Visible : Visibility.Collapsed;
        }
    }
    public Visibility IsFile
    {
        get {
            return File != null ? Visibility.Visible : Visibility.Collapsed;
        }
    }
    internal static Node Build(Source source)
    {
        Node root = new Node { Full = "", Depth = -1, Open = true };
        foreach (var file in source.Files)
        {
            Node n = root;
            string[] segments = file.Name.Split('/');
            if (segments.Length > 255)
                throw new IOException("项目目录层级过多。");
            foreach (string name in segments)
            {
                Node child;
                if (!n.Children.TryGetValue(name, out child))
                {
                    child = new Node { Title = name, Depth = n.Depth + 1, Parent = n,
                                       Full = (n == root ? "" : n.Full + "/") + name };
                    n.Children.Add(name, child);
                }
                n = child;
            }
            n.File = file;
            n.Bytes = file.Size;
            n.Count = 1;
            bool pick = source.Selection != "" &&
                        (file.Name == source.Selection ||
                         file.Name.StartsWith(source.Selection + "/", StringComparison.Ordinal));
            if (pick)
            {
                n.SelectedBytes = file.Size;
                n.Picked = 1;
            }
            for (Node a = n.Parent; a != null; a = a.Parent)
            {
                a.Count++;
                a.Bytes += file.Size;
                if (pick)
                {
                    a.Picked++;
                    a.SelectedBytes += file.Size;
                    a.Open = true;
                }
            }
        }
        return root;
    }
    internal void Mark(bool value, bool update = true)
    {
        int diff = (value ? Count : 0) - Picked;
        long delta = (value ? Bytes : 0) - SelectedBytes;
        if (diff == 0)
            return;
        Picked += diff;
        SelectedBytes += delta;
        Changed("Check");
        foreach (var child in Children.Values)
            child.Mark(value, false);
        if (update)
            for (Node n = Parent; n != null; n = n.Parent)
            {
                n.Picked += diff;
                n.SelectedBytes += delta;
                n.Changed("Check");
            }
    }
    internal IEnumerable<Node> Visible()
    {
        if (!Open)
            yield break;
        if (Sorted == null)
            Sorted = Children.Values.OrderBy(n => n.File != null)
                         .ThenBy(n => n.Title, StringComparer.OrdinalIgnoreCase)
                         .ToList();
        foreach (Node n in Sorted)
        {
            yield return n;
            if (n.Open)
                foreach (Node child in n.Visible())
                    yield return child;
        }
    }
    internal IEnumerable<Spec> Selection()
    {
        if (Picked == 0)
            yield break;
        if (File != null)
        {
            yield return File;
            yield break;
        }
        foreach (Node child in Children.Values)
            foreach (Spec f in child.Selection())
                yield return f;
    }
}
public sealed class FileRow : Notify
{
    internal Job Task;
    internal int Index;
    public string Name
    {
        get {
            return Task.Files[Index].Name;
        }
    }
    public string Size
    {
        get {
            return Format.Size(Task.Files[Index].Size);
        }
    }
    public string Status
    {
        get {
            if (Task.Finished || (Task.Live != null && Task.Live.Plan.Files[Index].Complete))
                return "已校验";
            if (!Task.Idle &&
                (Task.Live.Plan.Files[Index].Active || (Task.Live.Checking && Task.Live.Detail == Name)))
                return "处理中";
            return Task.State == "待下载" ? "待下载" : "—";
        }
    }
    public string Color
    {
        get {
            return Status == "已校验" ? "#138366" : Status == "处理中" ? "#286BC2" : "#738097";
        }
    }
}
public sealed partial class Job : Notify
{
    internal Engine Live;
    internal CancellationTokenSource Stop;
    internal double Rate;
    internal long Last;
    internal Stopwatch Clock;
    internal bool Finished
    {
        get {
            return State == "已完成";
        }
    }
    public bool Idle
    {
        get {
            return Stop == null;
        }
    }
    public bool Ready
    {
        get {
            return Idle || !Stop.IsCancellationRequested;
        }
    }
    public string Description
    {
        get {
            return Format.Kind(Kind) + "   /   " + Repo + "   ·   " + Rev.Substring(0, 8);
        }
    }
    public string Title
    {
        get {
            return Repo.Split('/').Last();
        }
    }
    public string Sub
    {
        get {
            return (Repo.Contains("/") ? Repo.Split('/')[0] : Format.Kind(Kind)) + "  ·  " +
                   Format.Size(Total);
        }
    }
    public string Info
    {
        get {
            return Repo + "\n" + Root;
        }
    }
    public string RepoText
    {
        get {
            return Repo;
        }
    }
    public string Location
    {
        get {
            return Root;
        }
    }
    public string Checks
    {
        get {
            return "已校验 " + Verified.ToString("N0") + " / " + Files.Count.ToString("N0");
        }
    }
    public string Status
    {
        get {
            return Idle ? State : (!Ready ? "正在暂停" : Live.Phase);
        }
    }
    public string Phase
    {
        get {
            if (!Idle && Live.Checking)
                return Status + "  " +
                       (100L * Interlocked.Read(ref Live.CheckPos) /
                        Math.Max(1, Interlocked.Read(ref Live.CheckTotal))) +
                       "%";
            return Status;
        }
    }
    public string Color
    {
        get {
            return !Idle ? "#2564BB" : Finished ? "#08795F" : State == "失败" ? "#B8422F" : "#637287";
        }
    }
    public string Action
    {
        get {
            return !Idle               ? (Ready ? "暂停下载" : "正在暂停")
                   : Finished          ? "校验并补全"
                   : State == "失败"   ? "重试"
                   : State == "待下载" ? "开始下载"
                                       : "继续下载";
        }
    }
    public double Percent
    {
        get {
            return Finished ? 100 : Total > 0? Math.Min(100, 100.0 * Done / Total) : 0;
        }
    }
    public string Fraction
    {
        get {
            return Percent.ToString("0.0") + "%";
        }
    }
    public string Speed
    {
        get {
            return Rate > 0? Format.Size(Rate) + "/s" : "—";
        }
    }
    public string Amount
    {
        get {
            return (Rate > 0 ? Speed + "  ·  " : "") + Fraction;
        }
    }
    public string Sizes
    {
        get {
            return Format.Size(Done) + " / " + Format.Size(Total);
        }
    }
    public string Eta
    {
        get {
            return Finished ? "已完成" : Rate > 0? Format.Left((Total - Done) / Rate) : "—";
        }
    }
    public string Message
    {
        get {
            return Idle ? (Error ?? "") : Live.Hint;
        }
    }
    public Visibility ShowMessage
    {
        get {
            return Message == "" ? Visibility.Collapsed : Visibility.Visible;
        }
    }
    public string Current
    {
        get {
            if (!Idle)
                return Live.CurrentFiles;
            if (Finished)
                return "全部文件均已通过完整性校验。";
            if (State == "已暂停")
                return "已保存进度，继续时会先校验已有文件。";
            return State == "失败" ? "请按提示处理后重试。" : "确认保存位置后，点击「开始下载」。";
        }
    }
    internal void Sample()
    {
        if (Idle)
            return;
        double seconds = Clock.Elapsed.TotalSeconds;
        long bytes = Interlocked.Read(ref Live.Received);
        if (seconds > .33)
        {
            double instant = (bytes - Last) / seconds;
            Rate = Rate <= 0 ? instant : Rate * 0.62 + instant * 0.38;
            if (Live.Checking || (instant == 0 && Rate < 16384))
                Rate = 0;
            Last = bytes;
            Clock.Restart();
        }
        Done = Interlocked.Read(ref Live.Done);
        Verified = Live.Verified;
        Changed();
    }
}
