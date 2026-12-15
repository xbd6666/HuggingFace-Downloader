using System;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using System.Windows.Markup;
using System.Windows.Media;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using System.Reflection;
using System.ComponentModel;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using Forms = System.Windows.Forms;

[assembly:AssemblyTitle("Hugging Face 公开项目下载器")]
[assembly:AssemblyVersion("1.0.0.0")]
[assembly:AssemblyFileVersion("1.0.0.0")]

internal sealed class Desktop
{
    internal readonly Window W;
    internal Library Store;
    internal ListBox Tasks, Files, History;
    internal TextBox Url, Folder;
    internal Button Fetch, Start, Queue, Toggle, Remove;
    internal CheckBox Subdir;
    internal Node Root;
    internal Source Source;
    internal List<FileRow> Rows;
    internal Job Current;
    internal CancellationTokenSource Reading;
    readonly DispatcherTimer Timer = new DispatcherTimer();
    bool closing, saveWarn;
    int ticks;
    internal T Part<T>(string name)
        where T : class
    {
        return (T)W.FindName(name);
    }
    internal Button B(string name)
    {
        return Part<Button>(name);
    }
    internal TextBlock T(string name)
    {
        return Part<TextBlock>(name);
    }
    void Visible(string name, bool yes)
    {
        Part<FrameworkElement>(name).Visibility = yes ? Visibility.Visible : Visibility.Collapsed;
    }
    internal Desktop(Library store)
    {
        Store = store;
        using (var f = Assembly.GetExecutingAssembly().GetManifestResourceStream("view.xaml")) W =
            (Window)XamlReader.Load(f);
        W.MaxHeight = SystemParameters.WorkArea.Height;
        W.MaxWidth = SystemParameters.WorkArea.Width;
        W.Width = Math.Min(W.Width, W.MaxWidth);
        W.Height = Math.Min(W.Height, W.MaxHeight);
        Url = Part<TextBox>("Url");
        Folder = Part<TextBox>("Folder");
        Subdir = Part<CheckBox>("Subdir");
        Tasks = Part<ListBox>("Jobs");
        Files = Part<ListBox>("Files");
        History = Part<ListBox>("History");
        Fetch = B("Fetch");
        Start = B("StartNow");
        Queue = B("SaveJob");
        Toggle = B("Toggle");
        Remove = B("Remove");
        Tasks.ItemsSource = Store.Jobs;
        Folder.Text = Store.Folder;
        Url.TextChanged += delegate
        {
            Visible("Placeholder", Url.Text.Length == 0);
            if (Source != null)
                ResetFiles();
        };
        Url.KeyDown += delegate(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter && Reading == null)
            {
                e.Handled = true;
                ReadUrl();
            }
        };
        Fetch.Click += delegate
        {
            if (Reading == null)
                ReadUrl();
            else
                Reading.Cancel();
        };
        B("New").Click += delegate
        {
            Tasks.SelectedIndex = -1;
            Show(null);
            Url.Focus();
            Url.SelectAll();
        };
        B("All").Click += delegate
        {
            if (Root != null)
                Root.Mark(true);
            Summary();
        };
        B("Clear").Click += delegate
        {
            if (Root != null)
                Root.Mark(false);
            Summary();
        };
        B("Browse").Click += delegate
        {
            ChooseFolder();
        };
        Subdir.Click += delegate
        {
            Summary();
        };
        Folder.TextChanged += delegate
        {
            Summary();
        };
        Files.AddHandler(ButtonBase.ClickEvent, new RoutedEventHandler(TreeClick));
        Files.MouseDoubleClick += delegate(object sender, MouseButtonEventArgs e)
        {
            DependencyObject el = e.OriginalSource as DependencyObject;
            while (el != null && el != Files)
            {
                if (el is ButtonBase)
                    return;
                if (el is ListBoxItem)
                {
                    Node n = ((ListBoxItem)el).DataContext as Node;
                    if (n != null)
                    {
                        if (n.File == null)
                            Fold(n);
                        else
                        {
                            n.Mark(n.Check != true);
                            Summary();
                        }
                    }
                    return;
                }
                el = VisualTreeHelper.GetParent(el);
            }
        };
        Files.PreviewKeyDown += delegate(object sender, KeyEventArgs e)
        {
            var n = Files.SelectedItem as Node;
            if (n == null)
                return;
            if (e.Key == Key.Space)
            {
                n.Mark(n.Check != true);
                Summary();
                e.Handled = true;
            }
            else if (n.File == null &&
                     (e.Key == Key.Enter || (e.Key == Key.Right && !n.Open) || (e.Key == Key.Left && n.Open)))
            {
                Fold(n);
                e.Handled = true;
            }
        };
        Tasks.SelectionChanged += delegate
        {
            Show(Tasks.SelectedItem as Job);
        };
        Queue.Click += delegate
        {
            Add(false);
        };
        Start.Click += delegate
        {
            Add(true);
        };
        Toggle.Click += delegate
        {
            if (Current == null)
                return;
            if (Current.Idle)
                Run(Current);
            else
                Pause(Current);
        };
        B("Open").Click += delegate
        {
            OpenFolder();
        };
        Remove.Click += delegate
        {
            var j = Current;
            if (j != null && j.Idle &&
                MessageBox.Show(W, "从列表移除「" + j.Title + "」？\n已下载的文件和续传缓存都会保留。",
                                "移除任务", MessageBoxButton.YesNo,
                                MessageBoxImage.Question) == MessageBoxResult.Yes)
                Forget(j);
        };
        W.Closing += Closing;
        W.Closed += delegate
        {
            Timer.Stop();
        };
        Timer.Interval = TimeSpan.FromMilliseconds(500);
        Timer.Tick += delegate
        {
            bool any = false;
            foreach (Job j in Store.Jobs)
                if (!j.Idle)
                {
                    j.Sample();
                    any = true;
                }
            if (any)
            {
                if (Current != null && !Current.Idle)
                    RefreshFiles();
                Counts();
                if (++ticks % 30 == 0)
                    Save();
            }
        };
        Timer.Start();
        Summary();
        Counts();
        if (Store.Jobs.Count > 0)
            Tasks.SelectedIndex = 0;
        else
            Show(null);
    }
    internal void Show(Job job)
    {
        Current = job;
        Visible("Editor", job == null);
        Visible("Details", job != null);
        Part<Grid>("Details").DataContext = job;
        Rows = job == null ? null
                           : Enumerable.Range(0, job.Files.Count)
                                 .Select(i => new FileRow { Task = job, Index = i })
                                 .ToList();
        History.ItemsSource = Rows;
    }
    void RefreshFiles()
    {
        if (Rows == null)
            return;
        if (VisualTreeHelper.GetChildrenCount(History) == 0)
            return;
        RefreshVisible(History);
    }
    void RefreshVisible(DependencyObject d)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(d); i++)
        {
            var child = VisualTreeHelper.GetChild(d, i);
            var l = child as ListBoxItem;
            if (l != null)
            {
                var row = l.DataContext as FileRow;
                if (row != null)
                    row.Changed();
            }
            else
                RefreshVisible(child);
        }
    }
    void Counts()
    {
        int running = Store.Jobs.Count(j => !j.Idle);
        T("Count").Text = Store.Jobs.Count.ToString();
        T("Rate").Text = Format.Size(Store.Jobs.Sum(j => j.Rate)) + "/s";
        T("Running").Text = running == 0 ? "空闲" : running + " 个任务运行中";
        Visible("NoJobs", Store.Jobs.Count == 0);
    }
    internal void ResetFiles()
    {
        Source = null;
        Root = null;
        Files.ItemsSource = null;
        Visible("Empty", true);
        T("TreeTitle").Text = "项目文件";
        T("TreeTitle").ToolTip = null;
        T("EmptyHead").Text = "等待读取项目";
        T("EmptyText").Text = "读取后，可勾选整个文件夹或单个文件。";
        B("All").IsEnabled = B("Clear").IsEnabled = false;
        Summary();
    }
    internal async void ReadUrl()
    {
        if (Reading != null)
            return;
        string text = Url.Text;
        ResetFiles();
        Reading = new CancellationTokenSource();
        CancellationToken token = Reading.Token;
        Fetch.Content = "取消读取";
        Url.IsReadOnly = true;
        T("EmptyHead").Text = "正在读取项目…";
        T("EmptyText").Text = "正在获取文件列表和大小。";
        try
        {
            Source source = null;
            Node root = await Task.Run(delegate {
                source = Hub.Fetch(text, token);
                return Node.Build(source);
            }, token);
            token.ThrowIfCancellationRequested();
            Display(source, root);
        }
        catch (Exception ex)
        {
            bool canceled = Reading.IsCancellationRequested;
            ResetFiles();
            T("EmptyHead").Text = canceled ? "已取消读取" : "无法读取项目";
            T("EmptyText").Text = canceled ? "点击「读取文件」可重新获取。" : ex.Message;
        }
        finally
        {
            Url.IsReadOnly = false;
            Fetch.Content = "读取文件";
            Reading.Dispose();
            Reading = null;
        }
    }
    internal void Display(Source source, Node root)
    {
        Source = source;
        Root = root;
        Files.ItemsSource = Root.Visible().ToList();
        Visible("Empty", false);
        T("TreeTitle").Text =
            Source.Title + "   ·   " + Root.Count.ToString("N0") + " 个文件   ·   " + Format.Size(Root.Bytes);
        T("TreeTitle").ToolTip = Source.Repo + "  ·  " + Source.Rev;
        B("All").IsEnabled = B("Clear").IsEnabled = true;
        Summary();
    }
    void TreeClick(object sender, RoutedEventArgs e)
    {
        ButtonBase b = e.OriginalSource as ButtonBase;
        if (b == null)
            return;
        Node n = b.DataContext as Node;
        if (n == null)
            return;
        if ((string)b.Tag == "fold")
            Fold(n);
        else
        {
            n.Mark(n.Check != true);
            Summary();
        }
        e.Handled = true;
    }
    internal void Fold(Node n)
    {
        var viewer = FindScroll(Files);
        double old = viewer == null ? 0 : viewer.VerticalOffset;
        n.Open = !n.Open;
        n.Changed("Arrow");
        Files.ItemsSource = Root.Visible().ToList();
        Files.SelectedItem = n;
        if (viewer != null)
            viewer.ScrollToVerticalOffset(old);
    }
    static ScrollViewer FindScroll(DependencyObject node)
    {
        if (node is ScrollViewer)
            return (ScrollViewer)node;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
        {
            var result = FindScroll(VisualTreeHelper.GetChild(node, i));
            if (result != null)
                return result;
        }
        return null;
    }
    string Destination()
    {
        string path = Folder.Text.Trim().Trim('"');
        if (!System.Text.RegularExpressions.Regex.IsMatch(path, @"^[a-zA-Z]:\\"))
            throw new IOException("请先选择本地磁盘上的保存目录。");
        string full = Path.GetFullPath(path);
        if (Subdir.IsChecked == true && Source != null)
            full = Path.Combine(full, Source.Title);
        if (full.Length > 3)
            full = full.TrimEnd('\\');
        if (full.Split('\\').Skip(1).Any(s => s.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                                              s.EndsWith(".") || s.EndsWith(" ")))
            throw new IOException("请检查保存目录名称。");
        return full;
    }
    internal void Summary()
    {
        bool valid = false;
        try
        {
            string path = Destination();
            T("Target").Text = "实际目录   " + path;
            T("Target").ToolTip = path;
            valid = true;
        }
        catch (Exception ex)
        {
            T("Target").Text = ex.Message;
        }
        string text = "已选 " + (Root == null ? 0 : Root.Picked).ToString("N0") + " 个文件  ·  " +
                      Format.Size(Root == null ? 0 : Root.SelectedBytes);
        T("Selection").Text = text;
        T("Selection").ToolTip = text;
        Start.IsEnabled = Queue.IsEnabled = valid && Root != null && Root.Picked > 0;
    }
    void ChooseFolder()
    {
        using (var dlg = new Forms.FolderBrowserDialog())
        {
            dlg.Description = "选择保存位置";
            dlg.ShowNewFolderButton = true;
            if (Directory.Exists(Folder.Text))
                dlg.SelectedPath = Folder.Text;
            if (dlg.ShowDialog(new HostWindow(W)) == Forms.DialogResult.OK)
                Folder.Text = dlg.SelectedPath;
        }
    }
    sealed class HostWindow : Forms.IWin32Window
    {
        readonly Window window;
        public HostWindow(Window w)
        {
            window = w;
        }
        public IntPtr Handle
        {
            get {
                return new System.Windows.Interop.WindowInteropHelper(window).Handle;
            }
        }
    }
    internal bool Save()
    {
        try
        {
            Store.Save();
            saveWarn = false;
            return true;
        }
        catch (Exception ex)
        {
            if (!saveWarn)
            {
                saveWarn = true;
                Warn("无法保存任务记录，请检查磁盘空间和权限。\n" + ex.Message);
            }
            return false;
        }
    }
    void Warn(string message)
    {
        MessageBox.Show(W, message, "Hugging Face 下载器", MessageBoxButton.OK, MessageBoxImage.Warning);
    }
    internal void Add(bool run)
    {
        try
        {
            if (Root == null || Root.Picked == 0)
                return;
            Job j = new Job { Repo = Source.Repo, Kind = Source.Kind, Rev = Source.Rev, Root = Destination(),
                              Files = Root.Selection().ToList() };
            j.Validate();
            if (File.Exists(j.Root))
                throw new IOException("目标位置是一个文件，请选择文件夹。");
            string old = Store.Folder;
            Store.Jobs.Insert(0, j);
            Store.Folder = Path.GetFullPath(Folder.Text.Trim().Trim('"'));
            if (!Save())
            {
                Store.Jobs.Remove(j);
                Store.Folder = old;
                return;
            }
            Tasks.Items.Refresh();
            Tasks.SelectedItem = j;
            Tasks.ScrollIntoView(j);
            Url.Text = "";
            ResetFiles();
            Counts();
            if (run)
                Run(j);
        }
        catch (Exception ex)
        {
            Warn(ex.Message);
        }
    }
    internal void Forget(Job j)
    {
        if (!j.Idle)
            return;
        int i = Store.Jobs.IndexOf(j);
        if (i < 0)
            return;
        Store.Jobs.RemoveAt(i);
        if (!Save())
        {
            Store.Jobs.Insert(i, j);
            return;
        }
        Tasks.Items.Refresh();
        Tasks.SelectedIndex = Math.Min(i, Store.Jobs.Count - 1);
        Show(Tasks.SelectedItem as Job);
        Counts();
    }
    void OpenFolder()
    {
        if (Current == null)
            return;
        try
        {
            string path = Current.Root;
            if (!Directory.Exists(path))
            {
                Warn("保存目录尚未创建。开始下载时会自动创建。");
                return;
            }
            Process.Start(
                new ProcessStartInfo("explorer.exe", "\"" + path + "\"") { UseShellExecute = true });
        }
        catch (Exception e)
        {
            Warn(e.Message);
        }
    }
    internal async void Run(Job job)
    {
        if (!job.Idle || closing)
            return;
        if (Store.Jobs.Any(j => !j.Idle &&
                                string.Equals(j.Root, job.Root, StringComparison.OrdinalIgnoreCase)))
        {
            Warn("此目录中已有任务正在写入。请暂停该任务或等它完成后再开始。");
            return;
        }
        job.Error = "";
        job.Stop = new CancellationTokenSource();
        job.Rate = 0;
        job.Last = 0;
        job.Clock = Stopwatch.StartNew();
        try
        {
            job.Validate();
            job.Live = new Engine(Pack.From(job));
            job.State = "下载中";
            job.Changed();
            Counts();
            Save();
            await Task.Run(() => job.Live.Run(job.Stop.Token));
            job.State = "已完成";
        }
        catch (Exception ex)
        {
            if (job.Stop.IsCancellationRequested)
                job.State = "已暂停";
            else
            {
                job.State = "失败";
                job.Error = ex.GetBaseException().Message;
            }
        }
        finally
        {
            if (job.Live != null)
                job.Sample();
            job.Stop.Dispose();
            job.Stop = null;
            job.Rate = 0;
            job.Changed();
            Counts();
            RefreshFiles();
            Save();
            if (closing && Store.Jobs.All(j => j.Idle))
                W.Close();
        }
    }
    internal void Pause(Job job)
    {
        if (!job.Idle && !job.Stop.IsCancellationRequested)
        {
            job.Stop.Cancel();
            job.Changed();
        }
    }
    void Closing(object sender, CancelEventArgs e)
    {
        if (Reading != null)
            Reading.Cancel();
        if (Store.Jobs.Any(j => !j.Idle))
        {
            e.Cancel = true;
            closing = true;
            W.Title = "正在保存进度…";
            W.IsEnabled = false;
            foreach (Job j in Store.Jobs)
                Pause(j);
        }
        else
            Save();
    }
}
internal static class EntryPoint
{
    [STAThread]
    public static int Main(string[] args)
    {
        bool testing = args.Length != 0;
        try
        {
            Engine.Configure();
            bool first;
            using (var mutex = new Mutex(true, @"Local\HubPublicDownloaderDesktop_v1", out first))
            {
                if (!first && !testing)
                {
                    MessageBox.Show("下载器已打开，请查看任务栏。", "Hugging Face 下载器");
                    return 0;
                }
                Application app = new Application();
                if (testing)
                {
                    if (args.Length != 1 || args[0] != "--check")
                        return 2;
                    Desktop d = new Desktop(new Library());
                    d.W.Measure(new Size(1060, 750));
                    d.W.Arrange(new Rect(0, 0, 1060, 750));
                    return 0;
                }
                Desktop main = new Desktop(Library.Load());
                return app.Run(main.W);
            }
        }
        catch (Exception e)
        {
            if (!testing)
                MessageBox.Show(e.GetBaseException().Message, "无法启动下载器", MessageBoxButton.OK,
                                MessageBoxImage.Error);
            return 1;
        }
    }
}
