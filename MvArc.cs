using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Forms;
using System.Xml;
using System.Xml.Serialization;

[assembly: System.Reflection.AssemblyTitle(Program.Name)]
[assembly: System.Reflection.AssemblyProduct(Program.Name)]

internal sealed class ClipItem
{
    public string Fingerprint;
    public string FilePath;
    public string Text;
    public DateTime Time;
    public string Name;
    public string Note;
    public DateTime? ArchivedAtUtc;
    public bool IsHint;

    public bool IsImage { get { return Text == null; } }
}

internal enum CardAction { Edit, Archive, Delete }

public sealed class CardProperties
{
    [XmlAttribute]
    public string Fingerprint { get; set; }
    public string Name { get; set; }
    public string Note { get; set; }
    public bool Archived { get; set; }
    public DateTime? ArchivedAtUtc { get; set; }
}

internal sealed class CardLibrary
{
    private static readonly XmlSerializer Serializer = new XmlSerializer(typeof(List<CardProperties>));
    private readonly string path;
    private Dictionary<string, CardProperties> entries = new Dictionary<string, CardProperties>();

    public CardLibrary(string path)
    {
        this.path = path;
        if (!File.Exists(path)) return;
        using (var stream = File.OpenRead(path))
        {
            var saved = (List<CardProperties>)Serializer.Deserialize(stream);
            foreach (CardProperties entry in saved)
                if (!string.IsNullOrEmpty(entry.Fingerprint)) entries[entry.Fingerprint] = entry;
        }
    }

    public CardProperties Get(string fingerprint)
    {
        CardProperties entry;
        entries.TryGetValue(fingerprint, out entry);
        return entry;
    }

    public void Save(CardProperties value)
    {
        var updated = new Dictionary<string, CardProperties>(entries);
        updated[value.Fingerprint] = value;
        Commit(updated);
    }

    public void Remove(string fingerprint)
    {
        var updated = new Dictionary<string, CardProperties>(entries);
        if (updated.Remove(fingerprint)) Commit(updated);
    }

    private void Commit(Dictionary<string, CardProperties> updated)
    {
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var settings = new XmlWriterSettings { Indent = true, NewLineHandling = NewLineHandling.Entitize };
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write))
            {
                using (XmlWriter writer = XmlWriter.Create(stream, settings))
                    Serializer.Serialize(writer, updated.Values.ToList());
                stream.Flush(true);
            }
            if (File.Exists(path)) File.Replace(temp, path, null);
            else File.Move(temp, path);
            entries = updated;
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }
}

internal static class Program
{
    public const string Name = "MvArc";
    public static readonly Icon Logo = LoadLogo();
    public static readonly Icon TrayLogo = new Icon(Logo, SystemInformation.SmallIconSize);

    private static Icon LoadLogo()
    {
        using (Stream stream = typeof(Program).Assembly.GetManifestResourceStream(Name + ".Logo"))
        {
            if (stream != null) return new Icon(stream);
        }
        return Icon.ExtractAssociatedIcon(typeof(Program).Assembly.Location) ?? SystemIcons.Application;
    }

    [STAThread]
    private static void Main()
    {
        bool created;
        using (var instance = new System.Threading.Mutex(true, @"Local\" + Name, out created))
        {
            if (!created) return;
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            using (var app = new MvArcApp())
                Application.Run(app);
        }
    }
}

internal sealed class MvArcApp : ApplicationContext
{
    private enum DeckState { Shown, EdgeHidden, SpiderHidden }

    private const int HistoryLimit = 12;
    private const int ArchivePageSize = 5;
    private const int LineTop = 40;
    private const int LineHeight = 4;
    private const int IdleMilliseconds = 5000;
    private const int AnimationMilliseconds = 230;
    private const int CopyBurstSize = 3;
    private const int CopyBurstMilliseconds = 2400;
    private static readonly string[] CopyNotices =
    {
        "已复制～", "复制成功", "文字复制好了", "复制完成，可以粘贴啦",
        "这段文字已复制", "已放进剪贴板", "收到，文字已复制", "直接粘贴就好",
        "好啦，可以粘贴了", "这段已经复制好了", "好了，文字在剪贴板里", "已复制，随时可以粘贴"
    };
    private static readonly string[] RapidCopyNotices =
    {
        "真的复制成功啦", "放心吧，复制好了", "这次也复制好啦", "复制好了，去粘贴吧～",
        "手速可以呀，这条也好了", "可以松手啦，这条收到了", "刚刚那一下也算数", "手速很快，我跟上啦",
        "叮，这次也收到了", "这条也好了，接着来", "放心，刚刚那段已经复制了", "好啦，可以切回去粘贴了",
        "复制键很忙，这条也好了", "这段稳稳地进剪贴板啦", "这回也成功，直接粘贴吧", "确认收到，最新这条也好了"
    };

    private readonly string copyDirectory;
    private readonly string screenshotDirectory;
    private readonly CardLibrary library;
    private readonly List<ClipItem> items = new List<ClipItem>();
    private readonly List<ClipItem> archiveIndex = new List<ClipItem>();
    private readonly List<ClipItem> archiveCards = new List<ClipItem>();
    private ClipItem firstUseHint;
    private readonly ArcWindow arc;
    private readonly ArtworkWindow artwork;
    private readonly Timer clipboardTimer;
    private readonly Timer activityTimer;
    private readonly Timer screenshotTimer = new Timer { Interval = 65 };
    private readonly NotifyIcon tray;
    private readonly TrayExitMenu trayMenu;
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private readonly NoticeStack noticeStack = new NoticeStack();
    private readonly AdaptiveInk ink = new AdaptiveInk();
    private readonly Queue<long> recentTextCopies = new Queue<long>(CopyBurstSize);
    private readonly Random copyNoticeRandom = new Random();
    private readonly List<string> remainingCopyNotices = new List<string>();
    private readonly List<string> remainingRapidCopyNotices = new List<string>();
    private string lastCopyNotice;
    private Rectangle screenBounds;
    private Rectangle workArea;
    private int dpi = 96;
    private long nextDisplayCheck;
    private long nextInkCheck;
    private int inkAmount;
    private long nextCoverageCheck;
    private int coveredSamples;
    private long lastActivity;
    private long animationStarted;
    private int animationStartOffset;
    private int offset;
    private DeckState deckState;
    private long edgeRecallAt;
    private int recallEdgeTouches;
    private long firstRecallEdgeTouch;
    private bool exiting;
    private bool disposed;
    private bool takingScreenshot;
    private bool readingClipboard;
    private bool restoreAfterScreenshot;
    private Point previousCursor = Cursor.Position;
    private uint? clipboardSequence;
    private bool showingArchives;
    private int archivePage;

    [DllImport("user32.dll")]
    private static extern uint GetClipboardSequenceNumber();

    public MvArcApp()
    {
        string root = AppDomain.CurrentDomain.BaseDirectory;
        copyDirectory = Path.Combine(root, "copy");
        screenshotDirectory = Path.Combine(root, "screenshot");
        Directory.CreateDirectory(copyDirectory);
        Directory.CreateDirectory(screenshotDirectory);
        library = new CardLibrary(Path.Combine(root, "library.xml"));
        if (!LoadStoredItems())
        {
            firstUseHint = new ClipItem
            {
                Fingerprint = "hint:" + Guid.NewGuid().ToString("N"),
                IsHint = true,
                Text = "复制文字或按 Alt+Q 截图，卡片挂上白线。复制后右下角有提示。\n" +
                    "拖卡可变成信封，放进输入框。截图也可拖到桌面或文件夹保存。\n" +
                    "卡片菜单可编辑、归档、删除。右击蛛网可隐藏、查看归档或退出。\n" +
                    "闲置 5 秒或上甩会收起，碰顶边召回。右击隐藏后，下拉蜘蛛召回。\n" +
                    "卡片多时，按住蛛网左右滑动。"
            };
        }
        clipboardSequence = GetClipboardSequenceNumber();

        arc = new ArcWindow();
        arc.ScreenshotRequested += CaptureScreenshot;
        MainForm = arc;
        artwork = new ArtworkWindow(Path.Combine(root, "UI"));
        artwork.InteractionStarted += RaiseDeck;
        artwork.HideRequested += delegate { Animate(DeckState.SpiderHidden); };
        artwork.FlingHideRequested += HideAtEdge;
        artwork.RecallRequested += delegate { Reveal(pulledSpider: true); };
        artwork.ExitRequested += RequestExit;
        artwork.RecentArchivesRequested += ToggleRecentArchives;
        artwork.ArchivePageRequested += ChangeArchivePage;
        artwork.LineChanged += UpdateLine;
        artwork.CardActionRequested += ChangeCard;
        artwork.DragEnded += delegate
        {
            lastActivity = clock.ElapsedMilliseconds;
            if (exiting) arc.BeginInvoke((MethodInvoker)ExitThread);
        };
        RefreshLayout();
        ShowWindows();

        trayMenu = new TrayExitMenu(() => dpi, RequestExit);
        tray = new NotifyIcon
        {
            Icon = Program.TrayLogo,
            Text = Program.Name,
            ContextMenuStrip = trayMenu,
            Visible = true
        };
        tray.DoubleClick += delegate { RaiseDeck(); };
        screenshotTimer.Tick += delegate { OpenScreenshotSelector(); };
        if (!arc.ScreenshotShortcutRegistered)
            tray.ShowBalloonTip(2500, Program.Name, "Alt+Q 已被其他程序占用。", ToolTipIcon.None);

        clipboardTimer = new Timer { Interval = 450 };
        clipboardTimer.Tick += delegate { ReadClipboard(); };
        arc.ClipboardUpdated += ReadClipboard;
        clipboardTimer.Start();

        activityTimer = new Timer { Interval = 16 };
        activityTimer.Tick += delegate { UpdateActivity(Cursor.Position); };
        lastActivity = clock.ElapsedMilliseconds;
        activityTimer.Start();
    }

    private bool LoadStoredItems()
    {
        var previous = items.ToDictionary(item => item.FilePath, StringComparer.OrdinalIgnoreCase);
        var loaded = new List<ClipItem>();
        var files = StoredFiles()
            .OrderByDescending(file => file.LastWriteTimeUtc)
            .ThenByDescending(file => file.Name, StringComparer.Ordinal);
        var fingerprints = new HashSet<string>();
        bool hasStoredContent = false;
        foreach (FileInfo file in files)
        {
            ClipItem item = ReadStoredItem(file);
            if (item == null) continue;
            hasStoredContent = true;
            if (!fingerprints.Add(item.Fingerprint)) continue;
            CardProperties properties = library.Get(item.Fingerprint);
            if (properties != null && properties.Archived) continue;
            ClipItem existing;
            if (previous.TryGetValue(item.FilePath, out existing) && existing.Fingerprint == item.Fingerprint)
                item = existing;
            item.Name = properties == null ? null : properties.Name;
            item.Note = properties == null ? null : properties.Note;
            loaded.Add(item);
            if (loaded.Count == HistoryLimit) break;
        }
        loaded.Reverse();
        items.Clear();
        items.AddRange(loaded);
        return hasStoredContent;
    }

    private IEnumerable<FileInfo> StoredFiles()
    {
        return new DirectoryInfo(copyDirectory).EnumerateFiles()
            .Concat(new DirectoryInfo(screenshotDirectory).EnumerateFiles());
    }

    private void ToggleRecentArchives()
    {
        if (showingArchives)
        {
            archiveIndex.Clear();
            UpdateArchivePage(0);
        }
        else
        {
            LoadArchiveIndex(0);
            if (!showingArchives)
            {
                noticeStack.Add("暂无近期归档。", clock.ElapsedMilliseconds, workArea, dpi, informational: true);
                return;
            }
        }
        RefreshLayout();
        RaiseDeck();
    }

    private void ChangeArchivePage(int direction)
    {
        if (!showingArchives) return;
        int previousPage = archivePage;
        UpdateArchivePage(archivePage + direction);
        if (archivePage == previousPage) return;
        RefreshLayout();
        RaiseDeck();
    }

    private void LoadArchiveIndex(int page)
    {
        archiveIndex.Clear();
        var found = new List<ClipItem>();
        var seen = new HashSet<string>();
        foreach (FileInfo file in StoredFiles().OrderByDescending(file => file.LastWriteTimeUtc))
        {
            ClipItem item = ReadStoredItem(file);
            if (item == null || !seen.Add(item.Fingerprint)) continue;
            CardProperties properties = library.Get(item.Fingerprint);
            if (properties == null || !properties.Archived) continue;
            item.Name = properties.Name;
            item.Note = properties.Note;
            item.ArchivedAtUtc = properties.ArchivedAtUtc ?? file.LastWriteTimeUtc;
            found.Add(item);
        }
        archiveIndex.AddRange(found.OrderByDescending(item => item.ArchivedAtUtc)
            .ThenByDescending(item => item.Time).ThenBy(item => item.Fingerprint, StringComparer.Ordinal));
        UpdateArchivePage(page);
    }

    private void UpdateArchivePage(int page)
    {
        int lastPage = Math.Max(0, (archiveIndex.Count - 1) / ArchivePageSize);
        archivePage = Math.Max(0, Math.Min(page, lastPage));
        archiveCards.Clear();
        archiveCards.AddRange(archiveIndex.Skip(archivePage * ArchivePageSize).Take(ArchivePageSize).Reverse());
        showingArchives = archiveCards.Count > 0;
        artwork.ShowingArchives = showingArchives;
        artwork.HasNewerArchives = archivePage > 0;
        artwork.HasOlderArchives = archivePage < lastPage;
    }

    private static ClipItem ReadStoredItem(FileInfo file)
    {
        try
        {
            var item = new ClipItem { FilePath = file.FullName, Time = file.LastWriteTime };
            switch (file.Extension.ToLowerInvariant())
            {
                case ".txt":
                    item.Text = File.ReadAllText(file.FullName, Encoding.UTF8);
                    if (string.IsNullOrWhiteSpace(item.Text)) return null;
                    item.Fingerprint = Fingerprint("T:", Encoding.UTF8.GetBytes(item.Text));
                    break;
                case ".png":
                case ".jpg":
                case ".jpeg":
                    using (Image image = Image.FromFile(file.FullName))
                        item.Fingerprint = Fingerprint("I:", ImageBytes(image));
                    break;
                default:
                    return null;
            }
            return item;
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        catch (ArgumentException) { }
        catch (ExternalException) { }
        catch (OutOfMemoryException) { } // GDI+ also reports this for invalid image files.
        return null;
    }

    private void ChangeCard(ClipItem item, CardAction action)
    {
        try
        {
            switch (action)
            {
                case CardAction.Edit:
                    using (var editor = new CardEditor(item, dpi))
                    {
                        if (editor.ShowDialog(arc) != DialogResult.OK) return;
                        var properties = new CardProperties
                        {
                            Fingerprint = item.Fingerprint,
                            Name = editor.CardName,
                            Note = editor.Note,
                            Archived = item.ArchivedAtUtc.HasValue,
                            ArchivedAtUtc = item.ArchivedAtUtc
                        };
                        library.Save(properties);
                        item.Name = properties.Name;
                        item.Note = properties.Note;
                    }
                    break;
                case CardAction.Archive:
                    library.Save(new CardProperties
                    {
                        Fingerprint = item.Fingerprint,
                        Name = item.Name,
                        Note = item.Note,
                        Archived = true,
                        ArchivedAtUtc = DateTime.UtcNow
                    });
                    items.Remove(item);
                    LoadStoredItems();
                    if (showingArchives) LoadArchiveIndex(archivePage);
                    break;
                case CardAction.Delete:
                    if (!CardPrompt.Show(arc, dpi, "永久删除卡片？", "这张卡片及其内容会从本地历史中删除。", "删除"))
                        return;
                    DeleteCard(item);
                    items.Remove(item);
                    LoadStoredItems();
                    if (showingArchives) LoadArchiveIndex(archivePage);
                    break;
            }
            RefreshLayout();
        }
        catch (IOException)
        {
            RefreshAfterCardError();
        }
        catch (UnauthorizedAccessException)
        {
            RefreshAfterCardError();
        }
        catch (InvalidOperationException)
        {
            RefreshAfterCardError();
        }
        finally
        {
            lastActivity = clock.ElapsedMilliseconds;
        }
    }

    private void DeleteCard(ClipItem item)
    {
        var duplicates = new List<FileInfo>();
        foreach (FileInfo file in StoredFiles())
        {
            if (string.Equals(file.FullName, item.FilePath, StringComparison.OrdinalIgnoreCase)) continue;
            ClipItem stored = ReadStoredItem(file);
            if (stored != null && stored.Fingerprint == item.Fingerprint) duplicates.Add(file);
        }

        CardProperties properties = library.Get(item.Fingerprint);
        library.Remove(item.Fingerprint);
        try
        {
            foreach (FileInfo duplicate in duplicates) duplicate.Delete();
            File.Delete(item.FilePath);
        }
        catch
        {
            if (properties != null) library.Save(properties);
            throw;
        }
        clipboardSequence = GetClipboardSequenceNumber();
    }

    private void RefreshAfterCardError()
    {
        RefreshLayout();
        CardPrompt.Show(arc, dpi, "未能完成操作", "无法写入本地卡片库。请检查文件是否被占用后重试。");
    }

    private void ReadClipboard()
    {
        if (exiting || takingScreenshot || readingClipboard || artwork.IsInteracting) return;
        uint sequence = GetClipboardSequenceNumber();
        if (sequence == 0 || sequence == clipboardSequence) return;

        readingClipboard = true;
        try
        {
            IDataObject clipboard = Clipboard.GetDataObject();
            var item = new ClipItem { Time = DateTime.Now };
            byte[] bytes = null;
            if (clipboard != null && clipboard.GetDataPresent(DataFormats.UnicodeText))
            {
                item.Text = clipboard.GetData(DataFormats.UnicodeText) as string;
                if (!string.IsNullOrWhiteSpace(item.Text))
                    bytes = Encoding.UTF8.GetBytes(item.Text);
            }
            else if (clipboard != null && clipboard.GetDataPresent(DataFormats.Bitmap))
            {
                using (Image image = clipboard.GetData(DataFormats.Bitmap) as Image)
                    if (image != null) bytes = ImageBytes(image);
            }
            if (sequence != GetClipboardSequenceNumber()) return;
            if (bytes != null) StoreCapture(item, bytes);
            clipboardSequence = sequence;
            if (bytes != null && !item.IsImage)
            {
                long now = clock.ElapsedMilliseconds;
                noticeStack.Add(GetCopyNotice(now), now, workArea, dpi);
            }
        }
        catch (ExternalException) { } // The clipboard can be temporarily locked by another process.
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        finally { readingClipboard = false; }
    }

    private string GetCopyNotice(long now)
    {
        while (recentTextCopies.Count > 0 && now - recentTextCopies.Peek() >= CopyBurstMilliseconds)
            recentTextCopies.Dequeue();
        if (recentTextCopies.Count == CopyBurstSize) recentTextCopies.Dequeue();
        recentTextCopies.Enqueue(now);

        bool rapid = recentTextCopies.Count == CopyBurstSize;
        List<string> remaining = rapid ? remainingRapidCopyNotices : remainingCopyNotices;
        if (remaining.Count == 0) remaining.AddRange(rapid ? RapidCopyNotices : CopyNotices);

        int previous = remaining.IndexOf(lastCopyNotice);
        int choice = copyNoticeRandom.Next(previous < 0 ? remaining.Count : remaining.Count - 1);
        if (previous >= 0 && choice >= previous) choice++;
        lastCopyNotice = remaining[choice];
        remaining.RemoveAt(choice);
        return lastCopyNotice;
    }

    private void StoreCapture(ClipItem item, byte[] bytes)
    {
        item.Fingerprint = Fingerprint(item.IsImage ? "I:" : "T:", bytes);
        CardProperties properties = library.Get(item.Fingerprint);
        if (items.Any(existing => existing.Fingerprint == item.Fingerprint)) return;
        if (properties != null && properties.Archived)
        {
            if (StoredFiles().Any(file =>
            {
                ClipItem stored = ReadStoredItem(file);
                return stored != null && stored.Fingerprint == item.Fingerprint;
            })) return;
            library.Remove(item.Fingerprint);
            properties = null;
        }

        string prefix = item.IsImage ? "截图_" : "文本_";
        string extension = item.IsImage ? ".png" : ".txt";
        string directory = item.IsImage ? screenshotDirectory : copyDirectory;
        item.FilePath = Path.Combine(directory, prefix + item.Time.ToString("yyyyMMdd_HHmmssfffffff") + extension);
        using (var file = new FileStream(item.FilePath, FileMode.CreateNew, FileAccess.Write))
            file.Write(bytes, 0, bytes.Length);
        if (properties != null)
        {
            item.Name = properties.Name;
            item.Note = properties.Note;
        }
        items.Add(item);
        if (items.Count > HistoryLimit) items.RemoveAt(0);
        firstUseHint = null;
        RefreshLayout();
        Reveal();
    }

    private void CaptureScreenshot()
    {
        if (exiting || takingScreenshot || artwork.IsInteracting) return;
        takingScreenshot = true;
        restoreAfterScreenshot = arc.Visible || artwork.RecallSpiderVisible;
        arc.Hide();
        artwork.Hide();
        artwork.HideRecallSpider();
        noticeStack.Clear();
        // Let the compositor remove our windows before taking the desktop snapshot.
        screenshotTimer.Start();
    }

    private void OpenScreenshotSelector()
    {
        screenshotTimer.Stop();
        try
        {
            if (exiting) return;
            using (var selector = new ScreenshotWindow(SystemInformation.VirtualScreen))
            {
                if (selector.ShowDialog() != DialogResult.OK) return;
                using (Bitmap selection = selector.CopySelection())
                {
                    StoreCapture(new ClipItem { Time = DateTime.Now }, ImageBytes(selection));
                    try { Clipboard.SetImage(selection); }
                    catch (ExternalException) { }
                    clipboardSequence = GetClipboardSequenceNumber();
                }
            }
            restoreAfterScreenshot = true;
        }
        catch (ExternalException) { ReportScreenshotError(); }
        catch (IOException) { ReportScreenshotError(); }
        catch (UnauthorizedAccessException) { ReportScreenshotError(); }
        finally
        {
            takingScreenshot = false;
            lastActivity = clock.ElapsedMilliseconds;
            previousCursor = Cursor.Position;
            if (!exiting && restoreAfterScreenshot)
            {
                if (deckState == DeckState.SpiderHidden) artwork.ShowRecallSpider();
                else
                {
                    Reveal();
                    ShowWindows();
                }
            }
        }
    }

    private void ReportScreenshotError()
    {
        tray.ShowBalloonTip(2500, Program.Name, "截图未能保存。", ToolTipIcon.None);
    }

    private static byte[] ImageBytes(Image image)
    {
        using (var bitmap = new Bitmap(image.Width, image.Height, PixelFormat.Format32bppArgb))
        using (var stream = new MemoryStream())
        {
            using (Graphics graphics = Graphics.FromImage(bitmap))
            {
                graphics.CompositingMode = CompositingMode.SourceCopy;
                graphics.DrawImageUnscaled(image, 0, 0);
            }
            bitmap.Save(stream, ImageFormat.Png);
            return stream.ToArray();
        }
    }

    private static string Fingerprint(string prefix, byte[] bytes)
    {
        using (SHA256 hash = SHA256.Create())
            return prefix + Convert.ToBase64String(hash.ComputeHash(bytes));
    }

    private int Scale(int value) { return DpiPixels.Scale(value, dpi); }

    private void RefreshLayout(bool resetDetachedCards = true)
    {
        Screen primary = Screen.PrimaryScreen;
        if (screenBounds != primary.Bounds)
        {
            arc.Location = primary.Bounds.Location;
            dpi = DpiPixels.ForWindow(arc);
            if (deckState != DeckState.Shown) offset = -(Scale(LineTop + LineHeight) + artwork.Height);
        }
        else if (deckState == DeckState.Shown && offset == 0)
        {
            dpi = DpiPixels.ForWindow(arc);
        }
        screenBounds = primary.Bounds;
        workArea = primary.WorkingArea;
        var displayed = items.Concat(archiveCards).ToList();
        if (firstUseHint != null) displayed.Add(firstUseHint);
        artwork.Render(displayed, screenBounds, workArea, dpi,
            screenBounds.Top + Scale(LineTop + LineHeight) + offset,
            resetDetachedCards);
        if (deckState != DeckState.Shown && !arc.Visible)
            offset = -(Scale(LineTop + LineHeight) + artwork.Height);
        PositionWindows();
        if (artwork.RecallSpiderVisible) artwork.ShowRecallSpider();
        if (deckState == DeckState.Shown && arc.Visible && artwork.HasCards && !artwork.Visible)
            artwork.Show();
    }

    private void PositionWindows()
    {
        UpdateLine();
        artwork.Top = screenBounds.Top + Scale(LineTop + LineHeight) + offset;
    }

    private void UpdateLine()
    {
        int y = screenBounds.Top + Scale(LineTop) + offset;
        int lineHeight = Scale(LineTop + LineHeight) - Scale(LineTop);
        arc.MoveLine(new Rectangle(screenBounds.Left, y, screenBounds.Width, lineHeight), artwork.Line, inkAmount);
    }

    private void ShowWindows(bool activateDeck = false)
    {
        if (artwork.HasCards) artwork.Show(activateDeck);
        arc.Show();
        arc.Raise(frontOfNormalWindows: activateDeck);
    }

    private void RaiseDeck()
    {
        if (deckState == DeckState.SpiderHidden)
        {
            artwork.RaiseRecallSpider();
            return;
        }
        if (deckState == DeckState.EdgeHidden)
        {
            Reveal();
            return;
        }
        lastActivity = clock.ElapsedMilliseconds;
        ShowWindows();
    }

    private void Reveal(bool pulledSpider = false)
    {
        lastActivity = clock.ElapsedMilliseconds;
        if (deckState == DeckState.Shown || (deckState == DeckState.SpiderHidden && !pulledSpider)) return;
        artwork.RestoreCards();
        Animate(DeckState.Shown);
        if (pulledSpider) nextCoverageCheck = clock.ElapsedMilliseconds + 800;
        // Transfer foreground activation while the dragged spider window still exists.
        ShowWindows(activateDeck: pulledSpider);
        artwork.HideRecallSpider();
    }

    private void HideAtEdge()
    {
        if (deckState != DeckState.Shown) return;
        previousCursor = Cursor.Position;
        Animate(DeckState.EdgeHidden);
        edgeRecallAt = animationStarted + AnimationMilliseconds;
    }

    private void Animate(DeckState state)
    {
        deckState = state;
        recallEdgeTouches = 0;
        coveredSamples = 0;
        animationStartOffset = offset;
        animationStarted = clock.ElapsedMilliseconds;
    }

    private void UpdateActivity(Point cursor)
    {
        if (exiting || takingScreenshot) return;
        long now = clock.ElapsedMilliseconds;
        bool moved = cursor != previousCursor;
        if (now >= nextDisplayCheck && !artwork.IsInteracting)
        {
            nextDisplayCheck = now + 750;
            Screen primary = Screen.PrimaryScreen;
            if (primary.Bounds != screenBounds || primary.WorkingArea != workArea ||
                (deckState == DeckState.Shown && offset == 0 && dpi != DpiPixels.ForWindow(arc)))
                RefreshLayout(false);
        }
        noticeStack.Update(now, workArea, dpi);
        UpdateCoverage(now);
        UpdateInk(now);
        Rectangle edge = new Rectangle(screenBounds.Left, screenBounds.Top, screenBounds.Width, Scale(13));
        bool enteredEdge = edge.Contains(cursor) && !edge.Contains(previousCursor);
        previousCursor = cursor;
        if (deckState == DeckState.SpiderHidden)
        {
            if (enteredEdge && artwork.RecallSpiderVisible && !artwork.IsInteracting)
            {
                if (recallEdgeTouches == 0 || now - firstRecallEdgeTouch > 2400)
                {
                    firstRecallEdgeTouch = now;
                    recallEdgeTouches = 0;
                }
                if (++recallEdgeTouches == 3)
                {
                    recallEdgeTouches = 0;
                    artwork.NudgeRecallSpider();
                }
            }
            artwork.UpdateRecallNudge();
        }
        else if (enteredEdge && now >= edgeRecallAt && !artwork.IsInteracting)
        {
            RaiseDeck();
        }
        else if (deckState == DeckState.Shown)
        {
            if (artwork.IsInteracting || (moved && artwork.HitArtwork(cursor)))
                lastActivity = now;
            if (now - lastActivity >= IdleMilliseconds) Animate(DeckState.EdgeHidden);
        }

        int target = deckState == DeckState.Shown ? 0 : -(Scale(LineTop + LineHeight) + artwork.Height);
        if (offset != target)
        {
            double progress = Math.Max(0.0, Math.Min(1.0,
                (double)(now - animationStarted) / AnimationMilliseconds));
            double remaining = 1.0 - progress;
            int next = target + (int)Math.Round((animationStartOffset - target) * remaining * remaining * remaining);
            if (next == offset) return;
            offset = next;
            PositionWindows();
        }
        if (deckState != DeckState.Shown && offset == target)
        {
            if (arc.Visible || artwork.Visible)
            {
                arc.Hide();
                artwork.Hide();
            }
            if (deckState == DeckState.SpiderHidden && !artwork.RecallSpiderVisible)
                artwork.ShowRecallSpider();
        }
    }

    private void UpdateInk(long now)
    {
        bool recallOnly = deckState == DeckState.SpiderHidden && artwork.RecallSpiderVisible;
        if (!recallOnly && deckState != DeckState.Shown) return;
        if (now >= nextInkCheck && !artwork.IsInteracting)
        {
            nextInkCheck = now + 155;
            int? luminance = AdaptiveInk.ReadBackground(screenBounds, dpi, recallOnly);
            if (luminance.HasValue) ink.Observe(luminance.Value, now);
        }
        int next = ink.Amount(now);
        if (next == inkAmount) return;
        inkAmount = next;
        artwork.SetInkAmount(inkAmount);
        UpdateLine();
    }

    private void UpdateCoverage(long now)
    {
        if (now < nextCoverageCheck || deckState == DeckState.SpiderHidden) return;
        if (artwork.IsInteracting || (deckState == DeckState.Shown && offset != 0))
        {
            coveredSamples = 0;
            return;
        }
        nextCoverageCheck = now + 175;
        bool covered = deckState == DeckState.EdgeHidden
            ? WindowCoverage.ForegroundFillsScreen(arc.Handle, screenBounds)
            : artwork.Visible
                ? artwork.IsCovered(screenBounds)
                : WindowCoverage.IsMostlyCovered(arc.Handle, Rectangle.Intersect(arc.Bounds, screenBounds));
        coveredSamples = covered ? coveredSamples + 1 : 0;
        if (coveredSamples >= 2) Animate(DeckState.SpiderHidden);
    }

    private void RequestExit()
    {
        if (exiting) return;
        exiting = true;
        // Let the menu finish dispatching its click before closing its windows.
        if (!artwork.IsDragging) arc.BeginInvoke((MethodInvoker)ExitThread);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !disposed)
        {
            disposed = true;
            exiting = true;
            clipboardTimer.Dispose();
            activityTimer.Dispose();
            screenshotTimer.Dispose();
            noticeStack.Dispose();
            tray.Visible = false;
            tray.Dispose();
            trayMenu.Dispose();
            artwork.Dispose();
            arc.Dispose();
        }
        base.Dispose(disposing);
    }
}

internal sealed class ArcWindow : LayeredWindow
{
    private const int ScreenshotHotKey = 1;
    private const int ClipboardUpdateMessage = 0x031D;
    private bool shortcutRegistered;
    private bool clipboardListenerRegistered;
    private CableProfile lastLine;
    private Size lineSize;
    private int lastInkAmount;

    public event Action ScreenshotRequested;
    public event Action ClipboardUpdated;
    public bool ScreenshotShortcutRegistered { get { return shortcutRegistered; } }

    public ArcWindow() : base(true)
    {
        Text = Program.Name;
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        shortcutRegistered = RegisterHotKey(Handle, ScreenshotHotKey, 0x4001, (uint)Keys.Q);
        clipboardListenerRegistered = AddClipboardFormatListener(Handle);
    }

    protected override void OnHandleDestroyed(EventArgs e)
    {
        if (shortcutRegistered) UnregisterHotKey(Handle, ScreenshotHotKey);
        shortcutRegistered = false;
        if (clipboardListenerRegistered) RemoveClipboardFormatListener(Handle);
        clipboardListenerRegistered = false;
        base.OnHandleDestroyed(e);
    }

    protected override void WndProc(ref Message message)
    {
        if (message.Msg == 0x0312 && message.WParam.ToInt32() == ScreenshotHotKey)
        {
            if (ScreenshotRequested != null) ScreenshotRequested();
            return;
        }
        if (message.Msg == ClipboardUpdateMessage)
        {
            if (ClipboardUpdated != null) ClipboardUpdated();
            return;
        }
        base.WndProc(ref message);
    }

    public void MoveLine(Rectangle bounds, CableProfile line, int inkAmount)
    {
        var position = new Point(bounds.X, bounds.Y + line.MinimumDepth);
        if (lastLine == line && lineSize == bounds.Size && lastInkAmount == inkAmount)
        {
            if (Location != position) Location = position;
            return;
        }

        lastLine = line;
        lineSize = bounds.Size;
        lastInkAmount = inkAmount;
        using (Bitmap bitmap = BuildLine(line, bounds.Width, bounds.Height, inkAmount))
            Present(bitmap, position);
    }

    private static Bitmap BuildLine(CableProfile line, int width, int thickness, int inkAmount)
    {
        Color wire = AdaptiveInk.Tint(Color.White, AdaptiveInk.DarkColor, inkAmount);
        int height = thickness + line.Span;
        var pixels = new int[width * height];
        for (int x = 0; x < width; x++)
        {
            float upper = line.ExactDepthAt(x) - line.MinimumDepth;
            float lower = upper + thickness;
            int first = (int)Math.Floor(upper);
            int last = (int)Math.Ceiling(lower);

            for (int y = first; y < last; y++)
            {
                float covered = Math.Min(lower, y + 1) - Math.Max(upper, y);
                int alpha = (int)Math.Round(255 * covered);
                if (alpha > 0)
                    pixels[y * width + x] = AdaptiveInk.SolidPixel(wire, alpha);
            }
        }
        return RasterPixels.Create(pixels, width, height);
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr window, int id, uint modifiers, uint key);

    [DllImport("user32.dll")]
    private static extern bool UnregisterHotKey(IntPtr window, int id);

    [DllImport("user32.dll")]
    private static extern bool AddClipboardFormatListener(IntPtr window);

    [DllImport("user32.dll")]
    private static extern bool RemoveClipboardFormatListener(IntPtr window);
}

internal sealed class ScreenshotWindow : Form
{
    private readonly Bitmap desktop;
    private Point origin;
    private Rectangle selection;
    private bool selecting;

    public ScreenshotWindow(Rectangle desktopBounds)
    {
        Icon = Program.Logo;
        desktop = new Bitmap(desktopBounds.Width, desktopBounds.Height, PixelFormat.Format24bppRgb);
        try
        {
            using (Graphics graphics = Graphics.FromImage(desktop))
                graphics.CopyFromScreen(desktopBounds.Location, Point.Empty, desktopBounds.Size);
        }
        catch
        {
            desktop.Dispose();
            throw;
        }
        AutoScaleMode = AutoScaleMode.None;
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = false;
        DoubleBuffered = true;
        Cursor = Cursors.Cross;
        Bounds = desktopBounds;
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        Activate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.DrawImageUnscaled(desktop, 0, 0);
        GraphicsState state = e.Graphics.Save();
        e.Graphics.ExcludeClip(selection);
        using (var shade = new SolidBrush(Color.FromArgb(100, Color.Black)))
            e.Graphics.FillRectangle(shade, ClientRectangle);
        e.Graphics.Restore(state);
        if (!selection.IsEmpty) e.Graphics.DrawRectangle(Pens.White, selection.X, selection.Y,
            selection.Width - 1, selection.Height - 1);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Right)
        {
            selecting = false;
            return;
        }
        if (e.Button != MouseButtons.Left) return;
        origin = e.Location;
        selecting = true;
        Capture = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (selecting) UpdateSelection(e.Location);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Right)
        {
            CancelSelection();
            return;
        }
        if (!selecting || e.Button != MouseButtons.Left) return;
        selecting = false;
        Capture = false;
        UpdateSelection(e.Location);
        if (selection.Width > 1 && selection.Height > 1) DialogResult = DialogResult.OK;
    }

    private void UpdateSelection(Point current)
    {
        selection = Rectangle.Intersect(ClientRectangle, Rectangle.FromLTRB(Math.Min(origin.X, current.X),
            Math.Min(origin.Y, current.Y), Math.Max(origin.X, current.X), Math.Max(origin.Y, current.Y)));
        Invalidate();
    }

    protected override bool ProcessCmdKey(ref Message message, Keys keyData)
    {
        if (keyData != Keys.Escape) return base.ProcessCmdKey(ref message, keyData);
        CancelSelection();
        return true;
    }

    private void CancelSelection()
    {
        selecting = false;
        Capture = false;
        DialogResult = DialogResult.Cancel;
    }

    public Bitmap CopySelection() { return desktop.Clone(selection, PixelFormat.Format24bppRgb); }

    protected override void Dispose(bool disposing)
    {
        if (disposing) desktop.Dispose();
        base.Dispose(disposing);
    }
}

internal sealed class CableProfile
{
    private readonly float[] depths;
    public readonly int MinimumDepth;
    public readonly int MaximumDepth;
    public int Span { get { return MaximumDepth - MinimumDepth; } }

    public CableProfile(int width, int[] anchors, float[] loads, int dpi, int pullAnchor = -1, int pull = 0)
    {
        depths = new float[width];
        if (anchors.Length == 0) return;

        int edge = width - 1;
        int limit = DepthLimit(dpi);
        double strength = DpiPixels.Scale(24, dpi) / Math.Sqrt(anchors.Length);
        int bendRadius = DpiPixels.Scale(42, dpi);
        int pivot = Math.Max(1, Math.Min(edge - 1, pullAnchor));
        int leftSpan = pivot;
        int rightSpan = edge - pivot;
        int pullBend = Math.Min(DpiPixels.Scale(34, dpi), Math.Min(leftSpan, rightSpan));
        float minDepth = 0;
        float maxDepth = 0;
        for (int x = 1; x < edge; x++)
        {
            double depth = 0;
            for (int slot = 0; slot < anchors.Length; slot++)
            {
                int anchor = Math.Max(1, Math.Min(edge - 1, anchors[slot]));
                int bend = Math.Min(bendRadius, Math.Min(anchor, edge - anchor));
                double distance = x - anchor;
                double leftSlope = 1.0 / anchor;
                double rightSlope = -1.0 / (edge - anchor);
                // Round the bend at the load while keeping a fixed end on each side.
                double deflection = Math.Abs(distance) < bend
                    ? 1 + (leftSlope + rightSlope) * distance / 2 +
                        (rightSlope - leftSlope) * (bend + distance * distance / bend) / 4
                    : 1 + distance * (distance <= 0 ? leftSlope : rightSlope);
                depth += loads[slot] * deflection;
            }
            depth = Math.Min(limit, depth * strength);
            if (pull != 0)
            {
                // Transfer the pull along both spans to the screen edges, rounding the loaded point.
                int span = x < pivot ? leftSpan : rightSpan;
                double distance = Math.Abs(x - pivot);
                if (distance < pullBend)
                {
                    double fraction = distance / pullBend;
                    distance = pullBend * fraction * fraction * (2 - fraction);
                }
                depth += pull * (1 - distance / span);
            }
            depths[x] = (float)depth;
            minDepth = Math.Min(minDepth, depths[x]);
            maxDepth = Math.Max(maxDepth, depths[x]);
        }
        MinimumDepth = (int)Math.Floor(minDepth);
        MaximumDepth = (int)Math.Ceiling(maxDepth);
    }

    public static int DepthLimit(int dpi) { return DpiPixels.Scale(52, dpi); }

    public int DepthAt(int x)
    {
        return (int)Math.Round(ExactDepthAt(x));
    }

    public float ExactDepthAt(int x)
    {
        return x >= 0 && x < depths.Length ? depths[x] : 0;
    }
}

internal static class DpiPixels
{
    public static int Scale(int value, int dpi) { return (value * dpi + 48) / 96; }

    public static int ForWindow(Control window)
    {
        try
        {
            uint dpi = GetDpiForWindow(window.Handle);
            if (dpi != 0) return (int)dpi;
        }
        catch (EntryPointNotFoundException) { }

        using (Graphics graphics = window.CreateGraphics())
            return (int)Math.Round(graphics.DpiX);
    }

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr window);
}

internal static class WindowCoverage
{
    public static bool IsMostlyCovered(IntPtr surface, Rectangle footprint)
    {
        if (footprint.Width <= 0 || footprint.Height <= 0) return false;
        uint owner;
        GetWindowThreadProcessId(surface, out owner);
        var covers = new List<Rectangle>();
        IntPtr window = GetWindow(surface, 3); // The preceding window in Z order.
        for (int inspected = 0; window != IntPtr.Zero && inspected < 256; inspected++, window = GetWindow(window, 3))
        {
            Rectangle bounds;
            if (!GetCoverBounds(window, owner, out bounds) || !bounds.IntersectsWith(footprint)) continue;
            if (bounds.Contains(footprint)) return true;
            covers.Add(bounds);
        }
        return CoversMost(footprint, covers);
    }

    private static bool CoversMost(Rectangle footprint, List<Rectangle> covers)
    {
        if (covers.Count == 0) return false;
        const int columns = 7;
        const int rows = 5;
        int covered = 0;
        for (int y = 0; y < rows; y++)
        for (int x = 0; x < columns; x++)
        {
            var center = new Point(footprint.Left + footprint.Width * (2 * x + 1) / (2 * columns),
                footprint.Top + footprint.Height * (2 * y + 1) / (2 * rows));
            if (covers.Any(bounds => bounds.Contains(center))) covered++;
        }
        return covered * 5 >= columns * rows * 4;
    }

    public static bool ForegroundFillsScreen(IntPtr surface, Rectangle screen)
    {
        if (screen.Width <= 0 || screen.Height <= 0) return false;
        uint owner;
        GetWindowThreadProcessId(surface, out owner);
        Rectangle bounds;
        if (!GetCoverBounds(GetForegroundWindow(), owner, out bounds)) return false;
        bounds.Inflate(4, 4);
        return bounds.Contains(screen);
    }

    private static bool GetCoverBounds(IntPtr window, uint owner, out Rectangle bounds)
    {
        bounds = Rectangle.Empty;
        if (window == IntPtr.Zero || !IsWindowVisible(window) || IsIconic(window)) return false;
        uint process;
        GetWindowThreadProcessId(window, out process);
        if (process == owner || (GetWindowLong(window, -20) & 0x20) != 0) return false;
        int cloaked;
        if (DwmGetWindowAttribute(window, 14, out cloaked, sizeof(int)) == 0 && cloaked != 0) return false;
        NativeRect rect;
        if ((DwmGetWindowAttribute(window, 9, out rect, 16) != 0 || rect.Right <= rect.Left || rect.Bottom <= rect.Top) &&
            !GetWindowRect(window, out rect)) return false;
        bounds = Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom);
        return bounds.Width > 0 && bounds.Height > 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left, Top, Right, Bottom;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr window, uint command);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr window);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr window);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowLong(IntPtr window, int index);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr window, out NativeRect rect);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr window, int attribute, out NativeRect rect, int size);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr window, int attribute, out int value, int size);
}

internal sealed class AdaptiveInk
{
    public static readonly Color DarkColor = Color.FromArgb(37, 26, 44);
    public static readonly Color LightTrim = Color.FromArgb(243, 236, 246);
    private int consecutive;
    private int transitionFrom;
    private long transitionStarted;

    private bool dark;

    public void Observe(int luminance, long now)
    {
        bool opposite = dark ? luminance < 130 : luminance > 160;
        consecutive = opposite ? consecutive + 1 : 0;
        if (consecutive < 2) return;
        transitionFrom = Amount(now);
        transitionStarted = now;
        dark = !dark;
        consecutive = 0;
    }

    public int Amount(long now)
    {
        int target = dark ? 255 : 0;
        if (transitionFrom == target) return target;
        double t = Math.Max(0, Math.Min(1, (now - transitionStarted) / 240.0));
        return transitionFrom + (int)Math.Round((target - transitionFrom) * t * t * (3 - 2 * t));
    }

    public static int? ReadBackground(Rectangle screen, int dpi, bool recallOnly)
    {
        if (screen.Width <= 0 || screen.Height <= 0) return null;
        int width = recallOnly ? Math.Min(screen.Width, DpiPixels.Scale(170, dpi)) : screen.Width;
        int left = screen.Left + (screen.Width - width) / 2;
        int[] rows = recallOnly ? new[] { 20, 42, 68 } : new[] { 74, 115, 145, 158 };
        using (var sample = new Bitmap(width, rows.Length, PixelFormat.Format24bppRgb))
        {
            try
            {
                using (Graphics graphics = Graphics.FromImage(sample))
                {
                    for (int row = 0; row < rows.Length; row++)
                    {
                        int y = screen.Top + Math.Min(screen.Height - 1, DpiPixels.Scale(rows[row], dpi));
                        graphics.CopyFromScreen(left, y, 0, row, new Size(width, 1), CopyPixelOperation.SourceCopy);
                    }
                }
            }
            catch (Win32Exception) { return null; }
            catch (ExternalException) { return null; }
            return MedianLuminance(sample);
        }
    }

    private static int MedianLuminance(Bitmap rows)
    {
        const int sampleCount = 15;
        var values = new int[rows.Height * sampleCount];
        for (int row = 0; row < rows.Height; row++)
        for (int column = 0; column < sampleCount; column++)
        {
            int x = rows.Width * (2 * column + 1) / (2 * sampleCount);
            Color pixel = rows.GetPixel(x, row);
            values[row * sampleCount + column] = Luminance(pixel.R, pixel.G, pixel.B);
        }
        Array.Sort(values);
        return values[values.Length / 2];
    }

    private static int Luminance(int red, int green, int blue)
    {
        return (54 * red + 183 * green + 19 * blue + 128) >> 8;
    }

    public static int SolidPixel(Color color, int alpha)
    {
        return (alpha << 24) | ((color.R * alpha + 127) / 255 << 16) |
            ((color.G * alpha + 127) / 255 << 8) | (color.B * alpha + 127) / 255;
    }

    public static Color Tint(Color first, Color second, int amount)
    {
        return Color.FromArgb(BlendChannel(first.R, second.R, amount),
            BlendChannel(first.G, second.G, amount), BlendChannel(first.B, second.B, amount));
    }

    public static int BlendPixel(int first, int second, int amount)
    {
        if (first == second) return first;
        int red = BlendChannel((first >> 16) & 255, (second >> 16) & 255, amount);
        int green = BlendChannel((first >> 8) & 255, (second >> 8) & 255, amount);
        int blue = BlendChannel(first & 255, second & 255, amount);
        return (first & unchecked((int)0xff000000)) | (red << 16) | (green << 8) | blue;
    }

    private static int BlendChannel(int first, int second, int amount)
    {
        return (first * (255 - amount) + second * amount + 127) / 255;
    }

    public static int[] Darken(int[] source)
    {
        var result = new int[source.Length];
        for (int i = 0; i < source.Length; i++)
        {
            int pixel = source[i];
            int alpha = (int)((uint)pixel >> 24);
            if (alpha == 0) continue;
            int reverse = Math.Max(0, alpha - Luminance((pixel >> 16) & 255, (pixel >> 8) & 255, pixel & 255));
            int red = Mix(DarkColor.R, LightTrim.R, alpha, reverse);
            int green = Mix(DarkColor.G, LightTrim.G, alpha, reverse);
            int blue = Mix(DarkColor.B, LightTrim.B, alpha, reverse);
            result[i] = (alpha << 24) | (red << 16) | (green << 8) | blue;
        }
        return result;
    }

    private static int Mix(int dark, int light, int alpha, int reverse)
    {
        return (dark * alpha + (light - dark) * reverse + 127) / 255;
    }

    public static ColorMatrix SpriteMatrix(int amount)
    {
        float mix = amount / 255f;
        return new ColorMatrix
        {
            Matrix00 = 1 - mix + (DarkColor.R - LightTrim.R) * mix / 255f,
            Matrix11 = 1 - mix + (DarkColor.G - LightTrim.G) * mix / 255f,
            Matrix22 = 1 - mix + (DarkColor.B - LightTrim.B) * mix / 255f,
            Matrix40 = LightTrim.R * mix / 255f,
            Matrix41 = LightTrim.G * mix / 255f,
            Matrix42 = LightTrim.B * mix / 255f
        };
    }
}

internal static class RasterPixels
{
    public static Bitmap Create(int[] pixels, int width, int height)
    {
        var bitmap = new Bitmap(width, height, PixelFormat.Format32bppPArgb);
        BitmapData data = bitmap.LockBits(new Rectangle(0, 0, width, height),
            ImageLockMode.WriteOnly, bitmap.PixelFormat);
        try { Marshal.Copy(pixels, 0, data.Scan0, pixels.Length); }
        finally { bitmap.UnlockBits(data); }
        return bitmap;
    }

    public static int[] Read(Bitmap bitmap)
    {
        var pixels = new int[bitmap.Width * bitmap.Height];
        BitmapData data = bitmap.LockBits(new Rectangle(Point.Empty, bitmap.Size),
            ImageLockMode.ReadOnly, bitmap.PixelFormat);
        try { Marshal.Copy(data.Scan0, pixels, 0, pixels.Length); }
        finally { bitmap.UnlockBits(data); }
        return pixels;
    }
}

internal static class CardStyle
{
    public static readonly Color Paper = Color.FromArgb(254, 245, 254);
    public static readonly Color Outline = Color.FromArgb(39, 6, 6);
    public static readonly Color Text = Color.FromArgb(72, 42, 42);
    public static readonly Color Accent = Color.FromArgb(163, 40, 53);
    public static readonly Color Hover = Color.FromArgb(245, 224, 240);

    public static GraphicsPath Rounded(Rectangle bounds, int radius)
    {
        int diameter = Math.Max(2, Math.Min(Math.Min(bounds.Width, bounds.Height), radius * 2));
        var shape = new GraphicsPath();
        shape.AddArc(bounds.Left, bounds.Top, diameter, diameter, 180, 90);
        shape.AddArc(bounds.Right - diameter, bounds.Top, diameter, diameter, 270, 90);
        shape.AddArc(bounds.Right - diameter, bounds.Bottom - diameter, diameter, diameter, 0, 90);
        shape.AddArc(bounds.Left, bounds.Bottom - diameter, diameter, diameter, 90, 90);
        shape.CloseFigure();
        return shape;
    }

    public static void PaintButton(Graphics graphics, Rectangle bounds, int dpi, bool emphasized)
    {
        int inset = DpiPixels.Scale(1, dpi);
        bounds.Inflate(-inset, -inset);
        using (GraphicsPath shape = Rounded(bounds, DpiPixels.Scale(8, dpi)))
        using (var fill = new SolidBrush(emphasized ? Hover : Paper))
        using (var pen = new Pen(Outline, Math.Max(1, DpiPixels.Scale(1, dpi))))
        {
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            graphics.FillPath(fill, shape);
            graphics.DrawPath(pen, shape);
        }
    }

    public static void PaintPanelOutline(Graphics graphics, Rectangle bounds, int dpi)
    {
        int inset = DpiPixels.Scale(1, dpi);
        bounds.Inflate(-inset, -inset);
        using (GraphicsPath shape = Rounded(bounds, DpiPixels.Scale(13, dpi)))
        using (var pen = new Pen(Outline, Math.Max(1, inset)))
        {
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            graphics.DrawPath(pen, shape);
        }
    }
}

internal sealed class TrayExitMenu : ContextMenuStrip
{
    private readonly Func<int> currentDpi;
    private readonly ToolStripMenuItem exitItem;
    private int dpi;
    private Font menuFont;

    public TrayExitMenu(Func<int> currentDpi, Action exit)
    {
        this.currentDpi = currentDpi;
        AutoSize = false;
        ShowImageMargin = false;
        ShowCheckMargin = false;
        DropShadowEnabled = false;
        Renderer = new TrayRenderer(this);
        exitItem = new ToolStripMenuItem("退出") { AutoSize = false, Margin = Padding.Empty };
        exitItem.Click += delegate { exit(); };
        Items.Add(exitItem);
        SetDpi(currentDpi());
    }

    protected override void OnOpening(CancelEventArgs e)
    {
        SetDpi(currentDpi());
        base.OnOpening(e);
    }

    private void SetDpi(int value)
    {
        if (dpi == value) return;
        dpi = value;
        Font previous = menuFont;
        menuFont = new Font("Microsoft YaHei UI", DpiPixels.Scale(15, dpi), GraphicsUnit.Pixel);
        Font = menuFont;
        if (previous != null) previous.Dispose();

        Size = new Size(DpiPixels.Scale(118, dpi), DpiPixels.Scale(46, dpi));
        exitItem.Size = new Size(Width, DpiPixels.Scale(40, dpi));
        using (GraphicsPath shape = CardStyle.Rounded(ClientRectangle, DpiPixels.Scale(13, dpi)))
            Region = new Region(shape);
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing && menuFont != null) menuFont.Dispose();
    }

    private sealed class TrayRenderer : ToolStripRenderer
    {
        private readonly TrayExitMenu menu;

        public TrayRenderer(TrayExitMenu menu) { this.menu = menu; }

        protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
        {
            e.Graphics.Clear(CardStyle.Paper);
        }

        protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
        {
            CardStyle.PaintPanelOutline(e.Graphics, menu.ClientRectangle, menu.dpi);
        }

        protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
        {
            var button = new Rectangle(Point.Empty, e.Item.Size);
            button.Inflate(-DpiPixels.Scale(7, menu.dpi), -DpiPixels.Scale(4, menu.dpi));
            CardStyle.PaintButton(e.Graphics, button, menu.dpi, e.Item.Selected);
        }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            TextRenderer.DrawText(e.Graphics, e.Text, e.TextFont, new Rectangle(Point.Empty, e.Item.Size),
                CardStyle.Accent, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
        }
    }
}

internal sealed class RoundedCardButton : Button
{
    private readonly int dpi;
    private bool hover;

    public RoundedCardButton(string text, int dpi)
    {
        this.dpi = dpi;
        Text = text;
        FlatStyle = FlatStyle.Flat;
        FlatAppearance.BorderSize = 0;
        UseVisualStyleBackColor = false;
        Cursor = Cursors.Hand;
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
            ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.Clear(CardStyle.Paper);
        CardStyle.PaintButton(e.Graphics, ClientRectangle, dpi, hover);
        TextRenderer.DrawText(e.Graphics, Text, Font, ClientRectangle, ForeColor,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        if (Focused && ShowFocusCues)
        {
            Rectangle cue = ClientRectangle;
            cue.Inflate(-DpiPixels.Scale(4, dpi), -DpiPixels.Scale(4, dpi));
            using (GraphicsPath path = CardStyle.Rounded(cue, DpiPixels.Scale(5, dpi)))
            using (var pen = new Pen(CardStyle.Accent) { DashStyle = DashStyle.Dot })
                e.Graphics.DrawPath(pen, path);
        }
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        if (dpi == 0 || Width < 2 || Height < 2) return;
        using (GraphicsPath path = CardStyle.Rounded(ClientRectangle, DpiPixels.Scale(8, dpi)))
            Region = new Region(path);
    }

    protected override void OnMouseEnter(EventArgs e)
    {
        base.OnMouseEnter(e);
        hover = true;
        Invalidate();
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        hover = false;
        Invalidate();
    }

    protected override void OnGotFocus(EventArgs e)
    {
        base.OnGotFocus(e);
        Invalidate();
    }

    protected override void OnLostFocus(EventArgs e)
    {
        base.OnLostFocus(e);
        Invalidate();
    }
}

internal class CardPanel : Form
{
    protected readonly int Dpi;
    protected bool DrawOutline = true;

    public CardPanel(string title, int dpi, int width, int height)
    {
        Dpi = dpi;
        Text = title;
        Icon = Program.Logo;
        AutoScaleMode = AutoScaleMode.None;
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.CenterScreen;
        ShowInTaskbar = false;
        BackColor = CardStyle.Paper;
        ForeColor = CardStyle.Text;
        DoubleBuffered = true;
        Font = new Font("Microsoft YaHei UI", Scale(15), GraphicsUnit.Pixel);
        ClientSize = new Size(Scale(width), Scale(height));
        using (GraphicsPath shape = CardStyle.Rounded(ClientRectangle, Scale(13)))
            Region = new Region(shape);
    }

    protected int Scale(int value) { return DpiPixels.Scale(value, Dpi); }

    protected void Place(Control control, int x, int y, int width, int height)
    {
        control.SetBounds(Scale(x), Scale(y), Scale(width), Scale(height));
        Controls.Add(control);
    }

    protected RoundedCardButton AddButton(string text, int x, int y, int width, int height)
    {
        var button = new RoundedCardButton(text, Dpi) { ForeColor = CardStyle.Text };
        Place(button, x, y, width, height);
        return button;
    }

    protected Label AddLabel(string text, int x, int y, int width, int height)
    {
        var label = new Label { Text = text, UseMnemonic = false };
        Place(label, x, y, width, height);
        return label;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        if (!DrawOutline) return;
        CardStyle.PaintPanelOutline(e.Graphics, ClientRectangle, Dpi);
    }
}

internal sealed class CardMenu : CardPanel
{
    private bool closing;
    public Rectangle ToggleBounds { get; set; }

    public CardMenu(int dpi, Point position, bool archived, Action<CardAction> pick)
        : base("卡片操作", dpi, 140, archived ? 78 : 112)
    {
        PlacePopup(position);
        AddButton("编辑", 7, 6, 126, 32).Click += delegate { pick(CardAction.Edit); };
        if (!archived) AddButton("归档", 7, 40, 126, 32).Click += delegate { pick(CardAction.Archive); };
        RoundedCardButton delete = AddButton("删除", 7, archived ? 40 : 74, 126, 32);
        delete.ForeColor = CardStyle.Accent;
        delete.Click += delegate { pick(CardAction.Delete); };
    }

    public CardMenu(int dpi, Point position, bool showingArchives, Action archives, Action older, Action newer, Action hide, Action exit)
        : base("蛛丝操作", dpi, 158, 112 + (older != null ? 34 : 0) + (newer != null ? 34 : 0))
    {
        PlacePopup(position);
        int y = 6;
        if (older != null)
        {
            AddButton("查看更早归档", 7, y, 144, 32).Click += delegate { Close(); older(); };
            y += 34;
        }
        if (newer != null)
        {
            AddButton("查看更新归档", 7, y, 144, 32).Click += delegate { Close(); newer(); };
            y += 34;
        }
        AddButton(showingArchives ? "收起归档" : "查看近期归档", 7, y, 144, 32)
            .Click += delegate { Close(); archives(); };
        AddButton("隐藏", 7, y + 34, 144, 32).Click += delegate { Close(); hide(); };
        RoundedCardButton quit = AddButton("退出", 7, y + 68, 144, 32);
        quit.ForeColor = CardStyle.Accent;
        quit.Click += delegate { Close(); exit(); };
    }

    private void PlacePopup(Point position)
    {
        StartPosition = FormStartPosition.Manual;
        Rectangle work = Screen.FromPoint(position).WorkingArea;
        Location = new Point(Math.Max(work.Left, Math.Min(position.X, work.Right - Width)),
            Math.Max(work.Top, Math.Min(position.Y, work.Bottom - Height)));
    }

    protected override void OnDeactivate(EventArgs e)
    {
        base.OnDeactivate(e);
        if (!closing && !ToggleBounds.Contains(Cursor.Position)) Close();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        closing = true;
        base.OnFormClosing(e);
    }

    protected override bool ProcessCmdKey(ref Message message, Keys keyData)
    {
        if (keyData == Keys.Escape)
        {
            Close();
            return true;
        }
        return base.ProcessCmdKey(ref message, keyData);
    }
}

internal sealed class CardEditor : CardPanel
{
    private readonly TextBox name;
    private readonly TextBox note;
    public string CardName { get { return name.Text.Trim(); } }
    public string Note { get { return note.Text; } }

    public CardEditor(ClipItem item, int dpi) : base("编辑卡片", dpi, 352, 274)
    {
        DrawOutline = false;
        AddLabel("标题", 18, 48, 316, 23);
        name = new TextBox { Text = item.Name ?? string.Empty, AccessibleName = "标题", MaxLength = 120,
            BorderStyle = BorderStyle.None };
        Place(name, 18, 72, 316, 32);
        AddLabel("备注", 18, 115, 316, 23);
        note = new TextBox
        {
            Text = item.Note ?? string.Empty,
            AccessibleName = "备注",
            Multiline = true,
            BorderStyle = BorderStyle.None,
            ScrollBars = ScrollBars.Vertical,
            MaxLength = 4000
        };
        Place(note, 18, 139, 316, 77);
        RoundedCardButton cancel = AddButton("取消", 164, 229, 80, 32);
        RoundedCardButton save = AddButton("保存", 252, 229, 82, 32);
        cancel.DialogResult = DialogResult.Cancel;
        save.DialogResult = DialogResult.OK;
        CancelButton = cancel;
        AcceptButton = save;
        ActiveControl = name;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        TextRenderer.DrawText(e.Graphics, Text, Font,
            new Rectangle(Scale(18), Scale(12), Scale(316), Scale(28)), ForeColor,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
    }

    protected override void WndProc(ref Message message)
    {
        base.WndProc(ref message);
        if (message.Msg != 0x84 || message.Result != new IntPtr(1)) return;
        int screenPoint = unchecked((int)message.LParam.ToInt64());
        var point = PointToClient(new Point(unchecked((short)screenPoint), unchecked((short)(screenPoint >> 16))));
        if (point.Y >= 0 && point.Y < Scale(43)) message.Result = new IntPtr(2); // HTCAPTION
    }
}

internal sealed class CardPrompt : CardPanel
{
    private CardPrompt(int dpi, string title, string message, string confirm) : base(title, dpi, 340, 148)
    {
        AddLabel(title, 16, 15, 308, 24);
        AddLabel(message, 16, 47, 308, 46);
        if (confirm != null)
        {
            var cancel = AddButton("取消", 152, 99, 80, 34);
            cancel.DialogResult = DialogResult.Cancel;
            CancelButton = cancel;
            ActiveControl = cancel;
        }
        var accept = AddButton(confirm ?? "确定", 240, 99, 84, 34);
        accept.DialogResult = DialogResult.OK;
        if (confirm == null) AcceptButton = accept;
        else accept.ForeColor = CardStyle.Accent;
    }

    public static bool Show(Form owner, int dpi, string title, string message, string confirm = null)
    {
        using (var dialog = new CardPrompt(dpi, title, message, confirm))
            return dialog.ShowDialog(owner) == DialogResult.OK;
    }
}

internal static class ThreadWeb
{
    private const int TemplateWidth = 676;
    private const int TemplateHeight = 480;
    public const int DensityLevels = 3;

    // Original illustration coordinates, including the controls at both edges.
    private static readonly Point[] Controls =
    {
        new Point(0, 7), new Point(11, 7), new Point(201, 26), new Point(345, 20),
        new Point(471, 22), new Point(665, 19), new Point(676, 19)
    };

    public static int HookX(int width) { return (int)Math.Round(width * 331.0 / TemplateWidth); }

    public static int[] Align(Bitmap artwork, int width, int height, int density)
    {
        if (artwork == null) return new int[width * height];

        int[] original;
        using (var bitmap = new Bitmap(width, height, PixelFormat.Format32bppPArgb))
        {
            using (Graphics graphics = Graphics.FromImage(bitmap))
            using (var attributes = new ImageAttributes())
            {
                graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
                graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
                attributes.SetWrapMode(WrapMode.TileFlipXY);
                DrawExtraThreads(graphics, width, height, density);
                graphics.DrawImage(artwork, new Rectangle(0, 0, width, height), 0, 0, artwork.Width,
                    artwork.Height, GraphicsUnit.Pixel, attributes);
            }
            original = RasterPixels.Read(bitmap);
        }

        // Lift the five existing tips into the wire and keep the middle and lower art intact.
        var aligned = (int[])original.Clone();
        int band = height / 4;
        int interval = 0;
        for (int x = 0; x < width; x++)
        {
            float ux = x * (float)TemplateWidth / width;
            while (ux > Controls[interval + 1].X) interval++;
            Point left = Controls[interval];
            Point right = Controls[interval + 1];
            float t = (ux - left.X) / (right.X - left.X);
            float lift = (left.Y + (right.Y - left.Y) * t) * height / TemplateHeight;
            for (int y = 0; y < band; y++)
            {
                float fade = 1 - (float)y / band;
                float sourceY = y + lift * fade * fade;
                int row = (int)sourceY;
                aligned[y * width + x] = Blend(original[row * width + x], original[(row + 1) * width + x], sourceY - row);
            }
        }
        return aligned;
    }

    public static int[] Vary(string key, int[] original, int width, int height, int dpi)
    {
        var random = new Random(Seed(key));
        var horizontal = new float[Controls.Length];
        var slack = new float[Controls.Length];
        float scale = dpi / 96f;
        for (int i = 1; i < Controls.Length - 1; i++)
        {
            float range = i == 1 || i == Controls.Length - 2 ? 1.2f : 4.2f;
            horizontal[i] = Offset(random, range * scale);
            slack[i] = Offset(random, 3.2f * scale);
        }

        // Smoothly blend neighboring control offsets and pin the lower stem.
        // Only the original illustration is resampled, so the original arc shapes and ink remain.
        var sideShift = new float[width];
        var verticalShift = new float[width];
        int interval = 0;
        for (int x = 0; x < width; x++)
        {
            float ux = x * (float)TemplateWidth / width;
            while (ux > Controls[interval + 1].X) interval++;
            float t = Smooth((ux - Controls[interval].X) / (Controls[interval + 1].X - Controls[interval].X));
            sideShift[x] = horizontal[interval] + (horizontal[interval + 1] - horizontal[interval]) * t;
            verticalShift[x] = slack[interval] + (slack[interval + 1] - slack[interval]) * t;
        }

        var pixels = (int[])original.Clone();
        int webHeight = Math.Max(1, height * 11 / 20);
        for (int y = 0; y < webHeight; y++)
        {
            float t = (float)y / webHeight;
            float sway = 1 - Smooth(t);
            float sag = 16 * t * t * (1 - t) * (1 - t);
            for (int x = 0; x < width; x++)
            {
                float sourceX = Math.Max(0, Math.Min(width - 1, x + sideShift[x] * sway));
                float sourceY = Math.Max(0, Math.Min(height - 1, y + verticalShift[x] * sag));
                int column = (int)sourceX;
                int row = (int)sourceY;
                int nextColumn = Math.Min(column + 1, width - 1);
                int nextRow = Math.Min(row + 1, height - 1);
                float along = sourceX - column;
                int a = Blend(original[row * width + column], original[row * width + nextColumn], along);
                int b = Blend(original[nextRow * width + column], original[nextRow * width + nextColumn], along);
                pixels[y * width + x] = Blend(a, b, sourceY - row);
            }
        }
        return pixels;
    }

    private static void DrawExtraThreads(Graphics graphics, int width, int height, int density)
    {
        if (density == 0) return;

        // These arcs cross the open cells and end inside the original ribs.
        using (var curves = new GraphicsPath())
        using (var tail = new GraphicsPath())
        using (var edge = new Pen(Color.FromArgb(39, 6, 6), 8.5f))
        using (var silk = new Pen(Color.FromArgb(255, 250, 245), 5.2f))
        {
            curves.AddBezier(210, 33, 250, 48, 299, 53, 342, 25);
            curves.StartFigure();
            curves.AddBezier(347, 33, 377, 50, 422, 52, 454, 32);
            tail.AddBezier(305, 450, 311, 447, 321, 458, 330, 451);
            if (density == 2)
            {
                curves.StartFigure();
                curves.AddBezier(68, 33, 120, 52, 175, 62, 215, 51);
                curves.StartFigure();
                curves.AddBezier(446, 45, 484, 70, 552, 62, 602, 40);
                tail.StartFigure();
                tail.AddBezier(331, 450, 338, 457, 345, 453, 349, 448);
            }

            GraphicsState original = graphics.Save();
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            graphics.ScaleTransform((float)width / TemplateWidth, (float)height / TemplateHeight);
            graphics.DrawPath(edge, curves);
            graphics.DrawPath(silk, curves);
            edge.Width = 5.5f;
            silk.Width = 3.5f;
            graphics.DrawPath(edge, tail);
            graphics.DrawPath(silk, tail);
            graphics.Restore(original);
        }
    }

    public static int PreferredDensity(string key) { return (int)(unchecked((uint)Seed(key)) % DensityLevels); }

    public static int Seed(string key)
    {
        int result = 17;
        foreach (char character in key) result = unchecked(result * 31 + character);
        return result;
    }

    private static float Smooth(float t) { return t * t * (3 - 2 * t); }

    private static float Offset(Random random, float amount)
    {
        return ((float)random.NextDouble() * 2 - 1) * amount;
    }

    public static int Blend(int a, int b, float amount)
    {
        if (a == b || amount <= 0) return a;
        int pixel = 0;
        for (int channel = 0; channel < 32; channel += 8)
        {
            int from = (a >> channel) & 255;
            int to = (b >> channel) & 255;
            pixel |= (int)(from + (to - from) * amount + 0.5f) << channel;
        }
        return pixel;
    }
}


internal sealed class ArtworkWindow : IDisposable
{
    private enum PanDirection { Undecided, Horizontal, Vertical }

    private const int CardWidth = 265;
    private const int CardHeight = 334;
    private const int CardTop = 124;
    private const int Gap = 28;
    private const int EnvelopeWidth = 196;
    private const int EnvelopeHeight = 124;
    private const int SpiderWidth = 220;
    private const int RingCenterY = 21;
    private const int BounceTravel = 16;
    private const int BounceMilliseconds = 560;
    private const int ReleaseBounceMilliseconds = 340;
    private const int ReleaseFirstFrameMilliseconds = 16;
    private const int CardPullTravel = 16;
    private const int CardReleaseTravel = 23;
    private const int CardPullMinimumMilliseconds = 38;
    private const int WebReboundMilliseconds = 680;
    private const int HiddenWebReturnMilliseconds = 290;
    private const double GlideDecay = 6.5;

    private sealed class ThreadPattern
    {
        public readonly int Density;
        private readonly int[] pixels;
        private int[] darkPixels;
        private int[] blendedPixels;
        private int blendedAmount;

        public ThreadPattern(int density, int[] pixels)
        {
            Density = density;
            this.pixels = pixels;
        }

        public int[] ForPalette(int amount)
        {
            if (amount == 0) return pixels;
            if (darkPixels == null) darkPixels = AdaptiveInk.Darken(pixels);
            if (amount == 255) return darkPixels;
            if (blendedPixels == null) blendedPixels = new int[pixels.Length];
            if (blendedAmount != amount)
            {
                for (int i = 0; i < pixels.Length; i++)
                    blendedPixels[i] = AdaptiveInk.BlendPixel(pixels[i], darkPixels[i], amount);
                blendedAmount = amount;
            }
            return blendedPixels;
        }
    }

    private sealed class CardDeparture
    {
        public readonly long StartedAt;
        public readonly float Load;
        public readonly Point Extension;
        public int Horizontal;

        public CardDeparture(long startedAt, float load, Point extension)
        {
            StartedAt = startedAt;
            Load = load;
            Extension = extension;
        }
    }

    private readonly LayeredWindow threads = new LayeredWindow(true);
    private readonly LayeredWindow cards = new LayeredWindow(false);
    private readonly LayeredWindow threadInput = new LayeredWindow(false);
    private readonly LayeredWindow recallSpider = new LayeredWindow(false) { TopMost = true };
    private CardMenu threadMenu;
    private readonly Bitmap card;
    private readonly Bitmap threadArtwork;
    private readonly Bitmap whiteSpider;
    private readonly Bitmap cardSpider;
    private readonly List<ClipItem> visible = new List<ClipItem>();
    private readonly List<Bitmap> cardFaces = new List<Bitmap>();
    private readonly List<ThreadPattern> threadSprites = new List<ThreadPattern>();
    private readonly Dictionary<string, ThreadPattern> threadCache = new Dictionary<string, ThreadPattern>();
    private readonly HashSet<ClipItem> detached = new HashSet<ClipItem>();
    private readonly Dictionary<ClipItem, long> arrivals = new Dictionary<ClipItem, long>();
    private readonly Dictionary<ClipItem, CardDeparture> departures = new Dictionary<ClipItem, CardDeparture>();
    private readonly Stopwatch arrivalClock = Stopwatch.StartNew();
    private readonly Stopwatch recallNudgeClock = new Stopwatch();
    private readonly Timer suspensionTimer = new Timer { Interval = 16 };
    private readonly Timer panTimer = new Timer { Interval = 16 };
    private readonly Timer cardPullTimer = new Timer { Interval = 16 };
    private readonly Stopwatch cardPullClock = new Stopwatch();
    private readonly Stopwatch suspensionClock = Stopwatch.StartNew();
    private readonly Stopwatch reboundClock = new Stopwatch();
    private readonly Stopwatch webReturnClock = new Stopwatch();
    private readonly Stopwatch panClock = new Stopwatch();
    private readonly Stopwatch glideClock = new Stopwatch();
    private Bitmap threadSurface;
    private float[] loads = new float[0];
    private int[] bounceOffsets = new int[0];
    private int[][] alignedThreads;
    private Rectangle screenBounds;
    private int dpi = 96;
    private int surfaceWidth;
    private int left;
    private int top;
    private int scrollOffset;
    private int scrollLimit;
    private int rowInset;
    private Point panStart;
    private PanDirection panDirection;
    private ClipItem grabbedWeb;
    private ClipItem pulledWeb;
    private int webPull;
    private int webReturnFrom;
    private double webReturnVelocity;
    private bool webReturnWhileHiding;
    private double verticalPullVelocity;
    private int lastVerticalY;
    private int upwardStartY;
    private long upwardStartedAt;
    private long lastVerticalMoveAt;
    private int panOrigin;
    private int sampledCursor;
    private long sampledAt;
    private double panVelocity;
    private int glideFrom;
    private double glideVelocity;
    private long glideEdgeAt;
    private int reboundFrom;
    private int reboundTarget;
    private bool panning;
    private int? recallDragStart;
    private int recallPull;
    private int recallNudgeY;
    private int recallNudgeSize;
    private int pressedSlot = -1;
    private Point cardPressPoint;
    private Point cardGrabPoint;
    private Point cardPull;
    private bool dragging;
    private bool suspensionNeedsPaint;
    private int inkAmount;
    private int paintedInkAmount;
    private CardMenu menu;
    private ClipItem menuItem;
    private bool handlingCardAction;

    public event EventHandler DragEnded;
    public event Action InteractionStarted;
    public event Action LineChanged;
    public event Action ExitRequested;
    public event Action HideRequested;
    public event Action FlingHideRequested;
    public event Action RecallRequested;
    public event Action RecentArchivesRequested;
    public event Action<int> ArchivePageRequested;
    public event Action<ClipItem, CardAction> CardActionRequested;
    public CableProfile Line { get; private set; }
    public bool ShowingArchives { get; set; }
    public bool HasOlderArchives { get; set; }
    public bool HasNewerArchives { get; set; }
    public bool HasCards { get { return visible.Count > 0; } }

    public ArtworkWindow(string assetDirectory)
    {
        card = LoadArtwork(Path.Combine(assetDirectory, "card.png"), Program.Name + ".CardArtwork");
        threadArtwork = LoadArtwork(Path.Combine(assetDirectory, "spider-web.png"), Program.Name + ".ThreadArtwork");
        whiteSpider = LoadSpider(assetDirectory, "spider.png", "SpiderArtwork", hasSilk: true, whiten: true);
        cardSpider = LoadSpider(assetDirectory, "spider-alt.png", "AlternateSpiderArtwork", hasSilk: false, whiten: false);
        recallSpider.Cursor = Cursors.Hand;
        recallSpider.MouseDown += BeginRecall;
        recallSpider.MouseMove += MoveRecall;
        recallSpider.MouseUp += EndRecall;
        recallSpider.MouseCaptureChanged += delegate
        {
            if (!recallSpider.Capture && recallDragStart.HasValue) ResetRecallPull();
        };
        threadInput.Cursor = Cursors.Hand;
        threadInput.MouseDown += BeginPan;
        threadInput.MouseUp += delegate(object sender, MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Right) OpenThreadMenu(threadInput.PointToScreen(e.Location));
            else if (e.Button == MouseButtons.Left) StopPan(threadInput.PointToScreen(e.Location));
        };
        panTimer.Tick += delegate
        {
            if (panning)
            {
                Point cursor = Cursor.Position;
                if ((Control.MouseButtons & MouseButtons.Left) == 0) StopPan(cursor);
                else PanTo(cursor);
            }
            else if (glideClock.IsRunning) Glide();
            else Rebound();
        };
        cards.Cursor = Cursors.Hand;
        cards.MouseDown += OnCardMouseDown;
        cards.MouseMove += OnCardMouseMove;
        cards.MouseUp += delegate(object sender, MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left) ResetCardPress(repaint: true);
        };
        cards.MouseCaptureChanged += delegate { if (!cards.Capture) ResetCardPress(repaint: true); };
        cardPullTimer.Tick += delegate
        {
            if ((Control.MouseButtons & MouseButtons.Left) != 0) TrackCardPull(Cursor.Position);
            else ResetCardPress(repaint: true);
        };
        suspensionTimer.Tick += delegate { UpdateSuspension(); };
    }

    public bool IsDragging { get { return dragging; } }
    public bool IsInteracting
    {
        get { return dragging || panning || glideClock.IsRunning || reboundClock.IsRunning || pressedSlot >= 0 ||
            menu != null || threadMenu != null || handlingCardAction || recallDragStart.HasValue; }
    }
    public bool Visible { get { return cards.Visible; } }
    public bool RecallSpiderVisible { get { return recallSpider.Visible; } }
    public int Height
    {
        get
        {
            if (visible.Count == 0) return 1;
            int depth = Math.Max(CableProfile.DepthLimit(dpi), Line.MaximumDepth);
            return Scale(CardTop) + Scale(CardHeight) + VerticalStretchRoom + depth;
        }
    }

    public int Top
    {
        set
        {
            top = value;
            int upper = value + Line.MinimumDepth;
            threads.Top = upper;
            threadInput.Top = upper;
            cards.Top = value + Scale(CardTop) + CardSurfaceTop;
        }
    }

    public void Show(bool activateCards = false)
    {
        if (visible.Count == 0) return;
        if (threadSurface != null && paintedInkAmount != inkAmount) PaintThreadArtwork();
        threads.Show();
        cards.Show();
        threadInput.Show();
        if (activateCards) cards.Activate();
        threads.Raise(frontOfNormalWindows: activateCards);
        cards.Raise(frontOfNormalWindows: activateCards);
        threadInput.Raise(frontOfNormalWindows: activateCards);
    }

    public void Hide()
    {
        cards.Hide();
        threads.Hide();
        threadInput.Hide();
    }

    public bool IsCovered(Rectangle screen)
    {
        return WindowCoverage.IsMostlyCovered(cards.Handle, Rectangle.Intersect(cards.Bounds, screen));
    }

    public void SetInkAmount(int amount)
    {
        if (inkAmount == amount) return;
        inkAmount = amount;
        if (threadSurface != null && cards.Visible) PaintThreadArtwork();
        if (recallSpider.Visible) DrawRecallSpider();
    }

    public void ShowRecallSpider()
    {
        DrawRecallSpider();
        if (!recallSpider.Visible)
        {
            recallSpider.Show();
            recallSpider.Raise();
        }
    }

    public void RaiseRecallSpider()
    {
        if (recallSpider.Visible) recallSpider.Raise();
    }

    public void HideRecallSpider()
    {
        recallDragStart = null;
        recallPull = 0;
        ClearRecallNudge();
        if (!recallSpider.Visible) return;
        recallSpider.Capture = false;
        recallSpider.Hide();
    }

    private int RecallBodyTop { get { return Scale(34) + recallPull + recallNudgeY; } }

    private void BeginRecall(object sender, MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left || e.Y < RecallBodyTop) return;
        recallDragStart = recallSpider.PointToScreen(e.Location).Y;
        recallSpider.Capture = true;
        if (recallNudgeClock.IsRunning)
        {
            ClearRecallNudge();
            DrawRecallSpider();
        }
    }

    private void MoveRecall(object sender, MouseEventArgs e)
    {
        if (!recallDragStart.HasValue) return;
        int pull = Math.Max(0, Math.Min(Scale(80), recallSpider.PointToScreen(e.Location).Y - recallDragStart.Value));
        if (pull == recallPull) return;
        recallPull = pull;
        DrawRecallSpider();
    }

    private void EndRecall(object sender, MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left || !recallDragStart.HasValue) return;
        bool pulled = recallSpider.PointToScreen(e.Location).Y - recallDragStart.Value >= Scale(42);
        if (pulled && RecallRequested != null) RecallRequested();
        else ResetRecallPull();
    }

    private void ResetRecallPull()
    {
        recallDragStart = null;
        recallSpider.Capture = false;
        if (recallPull == 0) return;
        recallPull = 0;
        DrawRecallSpider();
    }

    public void NudgeRecallSpider()
    {
        if (recallSpider.Visible && !recallDragStart.HasValue && !recallNudgeClock.IsRunning)
            recallNudgeClock.Restart();
    }

    public void UpdateRecallNudge()
    {
        if (!recallNudgeClock.IsRunning) return;
        double progress = Math.Min(1, recallNudgeClock.ElapsedMilliseconds / 760.0);
        double wave = Math.Sin(4 * Math.PI * progress);
        int y = (int)Math.Round(Scale(15) * wave * (1 - 0.5 * progress));
        int size = (int)Math.Round(Scale(5) * wave * (1 - 0.25 * progress));
        if (progress >= 1) recallNudgeClock.Stop();
        if (y == recallNudgeY && size == recallNudgeSize) return;
        recallNudgeY = y;
        recallNudgeSize = size;
        DrawRecallSpider();
    }

    private void ClearRecallNudge()
    {
        recallNudgeClock.Reset();
        recallNudgeY = 0;
        recallNudgeSize = 0;
    }

    private void DrawRecallSpider()
    {
        int width = Scale(54);
        int bodyTop = RecallBodyTop;
        int bodyWidth = Scale(40) + recallNudgeSize;
        int bodyHeight = whiteSpider == null ? Scale(24) : bodyWidth * whiteSpider.Height / whiteSpider.Width;
        var body = new Rectangle((width - bodyWidth) / 2, bodyTop, bodyWidth, bodyHeight);
        Color ink = AdaptiveInk.Tint(Color.White, AdaptiveInk.DarkColor, inkAmount);
        Color trim = AdaptiveInk.Tint(CardStyle.Outline, AdaptiveInk.LightTrim, inkAmount);
        using (var surface = new Bitmap(width, body.Bottom + Scale(4), PixelFormat.Format32bppPArgb))
        using (Graphics graphics = CreateGraphics(surface))
        using (var edge = new Pen(trim, Scale(3)))
        using (var silk = new Pen(ink, Scale(1)))
        {
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            int center = width / 2;
            graphics.DrawLine(edge, center, 0, center, bodyTop + Scale(4));
            graphics.DrawLine(silk, center, 0, center, bodyTop + Scale(4));
            if (whiteSpider == null)
            {
                using (var fill = new SolidBrush(ink)) graphics.FillEllipse(fill, body);
                graphics.DrawEllipse(edge, body);
            }
            else
            {
                using (var outline = new ImageAttributes())
                {
                    outline.SetWrapMode(WrapMode.TileFlipXY);
                    outline.SetColorMatrix(new ColorMatrix
                    {
                        Matrix00 = 0, Matrix11 = 0, Matrix22 = 0,
                        Matrix40 = trim.R / 255f, Matrix41 = trim.G / 255f, Matrix42 = trim.B / 255f
                    });
                    for (int x = -1; x <= 1; x++)
                    for (int y = -1; y <= 1; y++)
                    {
                        var shadow = body;
                        shadow.Offset(x * Scale(1), y * Scale(1));
                        graphics.DrawImage(whiteSpider, shadow, 0, 0, whiteSpider.Width, whiteSpider.Height, GraphicsUnit.Pixel, outline);
                    }
                }
                if (inkAmount == 0) DrawAsset(graphics, whiteSpider, body);
                else
                {
                    using (var tone = new ImageAttributes())
                    {
                        tone.SetWrapMode(WrapMode.TileFlipXY);
                        tone.SetColorMatrix(AdaptiveInk.SpriteMatrix(inkAmount));
                        graphics.DrawImage(whiteSpider, body, 0, 0, whiteSpider.Width, whiteSpider.Height, GraphicsUnit.Pixel, tone);
                    }
                }
            }
            recallSpider.Present(surface, new Point(screenBounds.Left + (screenBounds.Width - width) / 2, screenBounds.Top));
        }
    }

    private void OpenThreadMenu(Point position)
    {
        if (panning) return;
        StopGlide();
        if (threadMenu != null) threadMenu.Close();
        Action older = HasOlderArchives ? (Action)delegate
        {
            if (ArchivePageRequested != null) ArchivePageRequested(1);
        } : null;
        Action newer = HasNewerArchives ? (Action)delegate
        {
            if (ArchivePageRequested != null) ArchivePageRequested(-1);
        } : null;
        threadMenu = new CardMenu(dpi, position, ShowingArchives,
            delegate { if (RecentArchivesRequested != null) RecentArchivesRequested(); },
            older, newer,
            delegate { if (HideRequested != null) HideRequested(); },
            delegate { if (ExitRequested != null) ExitRequested(); });
        threadMenu.FormClosed += delegate
        {
            threadMenu = null;
            if (DragEnded != null) DragEnded(this, EventArgs.Empty);
        };
        threadMenu.Show(threadInput);
    }

    public void RestoreCards()
    {
        if (detached.Count == 0) return;
        for (int slot = 0; slot < visible.Count; slot++) ReattachCard(slot);
        StartSuspension();
    }

    private bool ReattachCard(int slot)
    {
        ClipItem item = visible[slot];
        if (!detached.Remove(item)) return false;
        departures.Remove(item);
        bounceOffsets[slot] = 0;
        arrivals[item] = arrivalClock.ElapsedMilliseconds;
        return true;
    }

    public bool HitArtwork(Point screenPoint)
    {
        if (!cards.Visible || screenPoint.X < left || screenPoint.X >= left + surfaceWidth) return false;
        int x = screenPoint.X - left;
        int y = screenPoint.Y - top;
        if (FindSlot(new Point(x, y - Scale(CardTop))) >= 0) return true;
        return FindThreadSlot(x, y) >= 0;
    }

    private int FindThreadSlot(int x, int y)
    {
        if (x < 0 || x >= surfaceWidth) return -1;
        int depth = DepthAt(x);
        if (y < depth || y >= depth + Scale(86)) return -1;
        int nearest = -1;
        int best = int.MaxValue;
        for (int slot = 0; slot < visible.Count; slot++)
        {
            int start = ThreadStart(slot);
            if (x < start || x >= start + Scale(SpiderWidth)) continue;
            int distance = Math.Abs(x - SlotCenter(slot));
            if (distance >= best) continue;
            nearest = slot;
            best = distance;
        }
        return nearest;
    }

    private int Scale(int value) { return DpiPixels.Scale(value, dpi); }

    private static Bitmap LoadAsset(string path)
    {
        try { return new Bitmap(path); }
        catch (IOException) { return null; }
        catch (ArgumentException) { return null; }
        catch (ExternalException) { return null; }
    }

    private static Bitmap LoadArtwork(string path, string resource)
    {
        Bitmap artwork = LoadAsset(path);
        if (artwork != null) return artwork;
        using (Stream embedded = typeof(ArtworkWindow).Assembly.GetManifestResourceStream(resource))
        {
            if (embedded == null) return null;
            using (var bitmap = new Bitmap(embedded))
                return new Bitmap(bitmap);
        }
    }

    private static Bitmap LoadSpider(string directory, string file, string resource, bool hasSilk, bool whiten)
    {
        using (Bitmap icon = LoadArtwork(Path.Combine(directory, file), Program.Name + "." + resource))
        {
            if (icon == null) return null;
            // The original image includes silk. Each hanging pose draws its own strand.
            Rectangle body = hasSilk
                ? Rectangle.FromLTRB(0, icon.Height * 39 / 100, icon.Width, icon.Height)
                : VisibleBounds(icon);
            if (body.IsEmpty) return null;
            if (!whiten) return icon.Clone(body, PixelFormat.Format32bppArgb);

            var result = new Bitmap(body.Width, body.Height, PixelFormat.Format32bppArgb);
            for (int y = 0; y < body.Height; y++)
            for (int x = 0; x < body.Width; x++)
            {
                Color pixel = icon.GetPixel(x + body.Left, y + body.Top);
                if (pixel.A == 0) continue;
                int luminance = (pixel.R * 3 + pixel.G * 6 + pixel.B) / 10;
                int white = Math.Min(255, (255 - luminance) * 3 / 2);
                result.SetPixel(x, y, Color.FromArgb(pixel.A, white, white, white));
            }
            return result;
        }
    }

    private static Rectangle VisibleBounds(Bitmap icon)
    {
        int left = icon.Width;
        int top = icon.Height;
        int right = 0;
        int bottom = 0;
        for (int y = 0; y < icon.Height; y++)
        for (int x = 0; x < icon.Width; x++)
        {
            if (icon.GetPixel(x, y).A == 0) continue;
            left = Math.Min(left, x);
            top = Math.Min(top, y);
            right = Math.Max(right, x + 1);
            bottom = Math.Max(bottom, y + 1);
        }
        return right == 0 ? Rectangle.Empty : Rectangle.FromLTRB(left, top, right, bottom);
    }

    public void Render(List<ClipItem> items, Rectangle screen, Rectangle work, int displayDpi, int y,
        bool resetDetachedCards)
    {
        var previousLoads = new Dictionary<ClipItem, float>();
        for (int i = 0; i < visible.Count; i++) previousLoads.Add(visible[i], loads[i]);
        if (dpi != displayDpi || alignedThreads == null)
        {
            threadCache.Clear();
            dpi = displayDpi;
            alignedThreads = new int[ThreadWeb.DensityLevels][];
            for (int i = 0; i < alignedThreads.Length; i++)
                alignedThreads[i] = ThreadWeb.Align(threadArtwork, Scale(SpiderWidth), ThreadHeight, i);
        }
        screenBounds = screen;
        top = y;
        if (resetDetachedCards) detached.Clear();
        detached.IntersectWith(items);
        if (pulledWeb != null && !items.Contains(pulledWeb))
        {
            pulledWeb = null;
            webPull = 0;
            webReturnClock.Reset();
        }
        foreach (ClipItem item in departures.Keys.Where(item => !detached.Contains(item)).ToArray())
            departures.Remove(item);
        foreach (ClipItem item in arrivals.Keys.Where(item => !items.Contains(item)).ToArray())
            arrivals.Remove(item);
        visible.Clear();
        threadSprites.Clear();
        ClearCardFaces();
        var keys = new HashSet<string>(items.Select(ThreadKey));
        foreach (string key in threadCache.Keys.Where(key => !keys.Contains(key)).ToArray())
            threadCache.Remove(key);
        panTimer.Stop();
        glideClock.Reset();
        reboundClock.Reset();
        if (items.Count == 0)
        {
            loads = new float[0];
            bounceOffsets = new int[0];
            Hide();
            suspensionTimer.Stop();
            if (threadSurface != null) threadSurface.Dispose();
            threadSurface = null;
            SetLine(new int[0]);
            return;
        }

        visible.AddRange(items);
        loads = new float[visible.Count];
        bounceOffsets = new int[visible.Count];
        long arrivedAt = arrivalClock.ElapsedMilliseconds;
        int previousDensity = -1;
        for (int i = 0; i < visible.Count; i++)
        {
            ClipItem item = visible[i];
            if (!previousLoads.TryGetValue(item, out loads[i]))
            {
                if (!item.IsHint) arrivals[item] = arrivedAt;
                else if (previousLoads.Count == 0) loads[i] = 1;
            }
            string key = ThreadKey(item);
            ThreadPattern pattern;
            if (!threadCache.TryGetValue(key, out pattern))
            {
                int density = ThreadWeb.PreferredDensity(key);
                if (density == previousDensity) density = (density + 1) % alignedThreads.Length;
                int[] pixels = ThreadWeb.Vary(key, alignedThreads[density], Scale(SpiderWidth), ThreadHeight, dpi);
                if (!item.IsHint) pixels = HangSpiders(key, pixels);
                pattern = new ThreadPattern(density, pixels);
                threadCache.Add(key, pattern);
            }
            threadSprites.Add(pattern);
            previousDensity = pattern.Density;
            var face = new Bitmap(Scale(CardWidth), Scale(CardHeight), PixelFormat.Format32bppPArgb);
            cardFaces.Add(face);
            using (Graphics graphics = CreateGraphics(face))
                DrawCard(graphics, item);
        }
        int rowWidth = Scale((visible.Count - 1) * (CardWidth + Gap)) + Scale(CardWidth);
        surfaceWidth = Math.Min(work.Width, rowWidth + Scale(48));
        rowInset = Math.Max(Scale(24), (surfaceWidth - rowWidth) / 2);
        scrollLimit = Math.Max(0, rowWidth + Scale(48) - surfaceWidth);
        scrollOffset = resetDetachedCards ? scrollLimit : Math.Max(0, Math.Min(scrollLimit, scrollOffset));
        left = work.Left + (work.Width - surfaceWidth) / 2;
        UpdateCardBounces();
        UpdateDepartures();
        StartSuspension();
    }

    private void StartSuspension(bool deferPaint = false)
    {
        suspensionClock.Restart();
        suspensionTimer.Start();
        suspensionNeedsPaint = deferPaint;
        if (!deferPaint) PaintSuspension();
    }

    private void UpdateSuspension()
    {
        // The envelope has its own pointer updates, so cap full scene redraws during OLE dragging.
        if (dragging && !suspensionNeedsPaint && suspensionClock.ElapsedMilliseconds < 26) return;
        float step = Math.Min(1f, suspensionClock.ElapsedMilliseconds / 180f);
        suspensionClock.Restart();
        bool changed = UpdateCardBounces();
        changed |= UpdateDepartures();
        changed |= UpdateWebReturn();
        bool moving = false;
        for (int i = 0; i < loads.Length; i++)
        {
            if (departures.ContainsKey(visible[i])) continue;
            float target = detached.Contains(visible[i]) ? 0 : 1;
            if (target == loads[i]) continue;
            loads[i] = loads[i] < target ? Math.Min(target, loads[i] + step) : Math.Max(target, loads[i] - step);
            changed = true;
            moving |= loads[i] != target;
        }
        if (changed || suspensionNeedsPaint)
        {
            suspensionNeedsPaint = false;
            PaintSuspension();
        }
        if (!moving && arrivals.Count == 0 && departures.Count == 0 && !webReturnClock.IsRunning)
            suspensionTimer.Stop();
    }

    private bool UpdateDepartures()
    {
        if (departures.Count == 0) return false;
        long now = arrivalClock.ElapsedMilliseconds;
        bool changed = false;
        for (int slot = 0; slot < visible.Count; slot++)
        {
            ClipItem item = visible[slot];
            CardDeparture departure;
            if (!departures.TryGetValue(item, out departure)) continue;
            long age = now - departure.StartedAt;
            float load;
            Point extension;
            SampleDeparture(departure, age, dpi, out load, out extension);
            changed |= loads[slot] != load || bounceOffsets[slot] != extension.Y || departure.Horizontal != extension.X;
            loads[slot] = load;
            bounceOffsets[slot] = extension.Y;
            departure.Horizontal = extension.X;
            if (age >= ReleaseBounceMilliseconds) departures.Remove(item);
        }
        return changed;
    }

    private static void SampleDeparture(CardDeparture departure, long age, int dpi, out float load, out Point extension)
    {
        int recoil = departure.Extension.Y < -DpiPixels.Scale(3, dpi)
            ? DpiPixels.Scale(10, dpi) : -DpiPixels.Scale(24, dpi);
        double rebound = -recoil / 4.0;
        double offset;
        if (age < 105)
        {
            double remaining = 1 - age / 105.0;
            remaining *= remaining;
            load = (float)(departure.Load * remaining);
            extension = new Point((int)Math.Round(departure.Extension.X * remaining),
                (int)Math.Round(recoil + (departure.Extension.Y - recoil) * remaining));
            return;
        }
        if (age < 225)
        {
            double progress = EaseBounce((age - 105) / 120.0);
            load = (float)(0.16 * progress);
            offset = recoil + (rebound - recoil) * progress;
        }
        else
        {
            double remaining = 1 - EaseBounce(Math.Min(1, (age - 225) / (double)(ReleaseBounceMilliseconds - 225)));
            load = (float)(0.16 * remaining);
            offset = rebound * remaining;
        }
        extension = new Point(0, (int)Math.Round(offset));
    }

    private bool UpdateCardBounces()
    {
        bool changed = false;
        long now = arrivalClock.ElapsedMilliseconds;
        for (int slot = 0; slot < visible.Count; slot++)
        {
            ClipItem item = visible[slot];
            long started;
            if (!arrivals.TryGetValue(item, out started)) continue;
            long age = now - started;
            int next = BounceOffset(age, dpi);
            changed |= next != bounceOffsets[slot];
            bounceOffsets[slot] = next;
            if (age >= BounceMilliseconds) arrivals.Remove(item);
        }
        return changed;
    }

    private static int BounceOffset(long age, int dpi)
    {
        double offset;
        if (age < 210) offset = BounceTravel * EaseBounce(age / 210.0);
        else if (age < 425) offset = BounceTravel - (BounceTravel + 5) * EaseBounce((age - 210) / 215.0);
        else if (age < BounceMilliseconds) offset = -5 * (1 - EaseBounce((age - 425) / 135.0));
        else offset = 0;
        return (int)Math.Round(offset * dpi / 96.0);
    }

    private static double EaseBounce(double progress)
    {
        return (1 - Math.Cos(Math.PI * progress)) / 2;
    }

    private void PaintSuspension()
    {
        var onScreen = Enumerable.Range(0, visible.Count)
            .Where(slot => SlotCenter(slot) >= 0 && SlotCenter(slot) < surfaceWidth).ToArray();
        int[] centers = onScreen.Select(slot => left + SlotCenter(slot) - screenBounds.Left).ToArray();
        int pulledSlot = pulledWeb == null ? -1 : visible.IndexOf(pulledWeb);
        int anchor = pulledSlot < 0 ? -1 : left + SlotCenter(pulledSlot) - screenBounds.Left;
        Line = new CableProfile(screenBounds.Width, centers,
            onScreen.Select(slot => loads[slot] * (1 + (bounceOffsets[slot] + CardTug(slot).Y * 0.35f) / Scale(96))).ToArray(), dpi,
            anchor, pulledSlot >= 0 ? webPull : 0);
        PaintThreadArtwork();
        if (!dragging) PaintThreadInput();
        if (LineChanged != null) LineChanged();
    }

    private void PaintThreadArtwork()
    {
        Bitmap updated = PaintThreads();
        if (threadSurface != null) threadSurface.Dispose();
        threadSurface = updated;
        paintedInkAmount = inkAmount;
        threads.Present(threadSurface, new Point(left, top + Line.MinimumDepth));
        RenderCards(threadSurface);
    }

    private void SetLine(int[] centers)
    {
        Line = new CableProfile(screenBounds.Width, centers, loads, dpi);
        if (LineChanged != null) LineChanged();
    }

    private int SlotX(int slot) { return rowInset + Scale(slot * (CardWidth + Gap)) - scrollOffset; }
    private int SlotCenter(int slot) { return SlotX(slot) + Scale(CardWidth) / 2; }
    private int ThreadStart(int slot) { return SlotCenter(slot) - ThreadWeb.HookX(Scale(SpiderWidth)); }
    private int DepthAt(int x) { return Line.DepthAt(left - screenBounds.Left + x); }
    private Point CardTug(int slot) { return slot == pressedSlot ? cardPull : Point.Empty; }
    private int CardSurfaceTop { get { return Line.MinimumDepth + Math.Min(0, cardPull.Y); } }
    private int VerticalStretchRoom
    {
        get { return Scale(BounceTravel) + (cardPull.IsEmpty && departures.Count == 0 ? 0 : Scale(CardPullTravel)); }
    }

    private int ThreadTipX(int slot)
    {
        CardDeparture departure;
        return SlotCenter(slot) + (departures.TryGetValue(visible[slot], out departure)
            ? departure.Horizontal : CardTug(slot).X);
    }

    private int CardDepth(int slot)
    {
        return Math.Max(CardSurfaceTop, DepthAt(ThreadTipX(slot)) + bounceOffsets[slot] + CardTug(slot).Y);
    }

    private int ThreadExtension(int slot)
    {
        if (detached.Contains(visible[slot])) return bounceOffsets[slot];
        return CardDepth(slot) - DepthAt(ThreadTipX(slot));
    }
    private int ThreadHeight { get { return Scale(CardTop) + Scale(RingCenterY + 3); } }

    private void BeginPan(object sender, MouseEventArgs e)
    {
        if ((e.Button == MouseButtons.Left || e.Button == MouseButtons.Right) && InteractionStarted != null)
            InteractionStarted();
        if (e.Button != MouseButtons.Left || dragging) return;
        panStart = threadInput.PointToScreen(e.Location);
        int slot = FindThreadSlot(panStart.X - left, panStart.Y - top);
        if (slot < 0) return;
        grabbedWeb = visible[slot];
        panning = true;
        panDirection = PanDirection.Undecided;
        lastVerticalY = upwardStartY = panStart.Y;
        upwardStartedAt = lastVerticalMoveAt = 0;
        verticalPullVelocity = 0;
        sampledCursor = panStart.X;
        sampledAt = 0;
        panVelocity = 0;
        panClock.Restart();
        glideClock.Reset();
        reboundClock.Reset();
        int boundary = Math.Max(0, Math.Min(scrollLimit, scrollOffset));
        int elastic = scrollOffset - boundary;
        float limit = Scale(160);
        panOrigin = boundary + (int)Math.Round(elastic * limit /
            (0.55f * Math.Max(1, limit - Math.Abs(elastic))));
        threadInput.Capture = true;
        panTimer.Start();
    }

    private void PanTo(Point position)
    {
        if (!panning) return;
        if (panDirection == PanDirection.Undecided)
        {
            int across = Math.Abs(position.X - panStart.X);
            int vertical = Math.Abs(position.Y - panStart.Y);
            if (vertical >= Scale(8) && vertical > across)
                panDirection = PanDirection.Vertical;
            else if (across >= Scale(8) && across >= vertical)
                panDirection = PanDirection.Horizontal;
        }
        if (panDirection == PanDirection.Vertical)
        {
            FollowVerticalPan(position.Y);
            return;
        }
        if (panDirection != PanDirection.Horizontal || scrollLimit == 0) return;

        int cursor = position.X;
        if (cursor != sampledCursor)
        {
            long now = panClock.ElapsedMilliseconds;
            long elapsed = now - sampledAt;
            double sample = (sampledCursor - cursor) * 1000.0 / Math.Max(8, elapsed);
            panVelocity = elapsed <= 90 && Math.Sign(sample) == Math.Sign(panVelocity)
                ? panVelocity * 0.25 + sample * 0.75 : sample;
            sampledCursor = cursor;
            sampledAt = now;
        }
        int raw = panOrigin + panStart.X - cursor;
        SetScroll(ElasticScroll(raw));
    }

    private void FollowVerticalPan(int y)
    {
        if (y == lastVerticalY) return;
        long now = panClock.ElapsedMilliseconds;
        long elapsed = now - lastVerticalMoveAt;
        if (y > lastVerticalY)
        {
            upwardStartY = y;
            upwardStartedAt = now;
        }
        else if (elapsed > 110)
        {
            upwardStartY = lastVerticalY;
            upwardStartedAt = now;
        }
        lastVerticalY = y;
        lastVerticalMoveAt = now;
        int delta = y - panStart.Y;
        int range = Scale(86);
        int bounded = Math.Max(-range, Math.Min(range, delta));
        int displacement = bounded + RubberBand(delta - bounded, Scale(46));
        int previous = pulledWeb == grabbedWeb ? webPull : 0;
        double velocity = (displacement - previous) * 1000.0 / Math.Max(12, elapsed);
        verticalPullVelocity = elapsed <= 100 && Math.Sign(velocity) == Math.Sign(verticalPullVelocity)
            ? 0.25 * verticalPullVelocity + 0.75 * velocity
            : velocity;
        webReturnClock.Reset();
        if (pulledWeb == grabbedWeb && webPull == displacement) return;
        pulledWeb = grabbedWeb;
        webPull = displacement;
        PaintSuspension();
    }

    private bool UpdateWebReturn()
    {
        if (!webReturnClock.IsRunning) return false;
        long elapsed = webReturnClock.ElapsedMilliseconds;
        int duration = webReturnWhileHiding ? HiddenWebReturnMilliseconds : WebReboundMilliseconds;
        bool finished = elapsed >= duration;
        int next;
        if (finished) next = 0;
        else if (webReturnWhileHiding)
        {
            double progress = elapsed / (double)HiddenWebReturnMilliseconds;
            next = (int)Math.Round(webReturnFrom * Math.Exp(-5.6 * progress) * Math.Cos(2 * Math.PI * progress));
        }
        else next = WebReboundOffset(webReturnFrom, webReturnVelocity, elapsed);
        if (finished)
        {
            webReturnClock.Reset();
            pulledWeb = null;
        }
        if (next == webPull) return false;
        webPull = next;
        return true;
    }

    private static int WebReboundOffset(int start, double velocity, long elapsed)
    {
        if (elapsed >= WebReboundMilliseconds) return 0;
        const double damping = 5.7;
        const double frequency = 17.2;
        double seconds = elapsed / 1000.0;
        double phase = frequency * seconds;
        double momentum = (velocity + damping * start) / frequency;
        double displacement = Math.Exp(-damping * seconds) *
            (start * Math.Cos(phase) + momentum * Math.Sin(phase));
        // Fade the final few pixels out continuously when the spring is nearly at rest.
        double tail = 1 - EaseBounce(Math.Max(0, (elapsed - 560) / (double)(WebReboundMilliseconds - 560)));
        return (int)Math.Round(displacement * tail);
    }

    private int ElasticScroll(int raw)
    {
        int boundary = Math.Max(0, Math.Min(scrollLimit, raw));
        return boundary + RubberBand(raw - boundary, Scale(160));
    }

    private static int RubberBand(int excess, int range)
    {
        double scaled = Math.Abs(excess) * 0.55;
        return (int)Math.Round(Math.Sign(excess) * range * scaled / (range + scaled));
    }

    private void SetScroll(int value)
    {
        if (value == scrollOffset) return;
        scrollOffset = value;
        PaintSuspension();
    }

    private void StopPan(Point cursor)
    {
        if (!panning) return;
        PanTo(cursor);
        panning = false;
        threadInput.Capture = false;
        grabbedWeb = null;
        if (panDirection == PanDirection.Vertical)
        {
            long now = panClock.ElapsedMilliseconds;
            int up = upwardStartY - cursor.Y;
            bool fling = up >= Scale(30) && now - lastVerticalMoveAt <= 110 &&
                up * 1000.0 >= Scale(330) * Math.Max(65, lastVerticalMoveAt - upwardStartedAt);
            panTimer.Stop();
            SetScroll(Math.Max(0, Math.Min(scrollLimit, scrollOffset)));
            if (webPull != 0)
            {
                webReturnFrom = webPull;
                double speedLimit = Math.Min(Scale(420), Math.Abs(webPull) * 4.0);
                double freshness = Math.Max(0, 1 - (now - lastVerticalMoveAt) / 105.0);
                webReturnVelocity = Math.Max(-speedLimit, Math.Min(speedLimit, verticalPullVelocity * freshness));
                webReturnWhileHiding = fling;
                webReturnClock.Restart();
                StartSuspension(true);
            }
            else pulledWeb = null;
            if (fling && FlingHideRequested != null) FlingHideRequested();
        }
        else if (panDirection == PanDirection.Horizontal && scrollLimit > 0 &&
            scrollOffset >= 0 && scrollOffset <= scrollLimit &&
            panClock.ElapsedMilliseconds - sampledAt <= 95 && Math.Abs(panVelocity) >= Scale(100))
        {
            int speedLimit = Scale(4200);
            glideVelocity = Math.Max(-speedLimit, Math.Min(speedLimit, panVelocity));
            glideFrom = scrollOffset;
            glideEdgeAt = -1;
            glideClock.Restart();
            panTimer.Start();
        }
        else StartRebound();
        panClock.Stop();
        if (DragEnded != null) DragEnded(this, EventArgs.Empty);
    }

    private void Glide()
    {
        long elapsed = glideClock.ElapsedMilliseconds;
        double remaining = Math.Exp(-GlideDecay * elapsed / 1000.0);
        int raw = glideFrom + (int)Math.Round(glideVelocity * (1 - remaining) / GlideDecay);
        SetScroll(ElasticScroll(raw));
        if ((raw < 0 || raw > scrollLimit) && glideEdgeAt < 0)
            glideEdgeAt = elapsed;
        if (Math.Abs(glideVelocity * remaining) <= Scale(22) ||
            (glideEdgeAt >= 0 && elapsed - glideEdgeAt >= 95))
            StopGlide();
    }

    private void StopGlide()
    {
        if (!glideClock.IsRunning) return;
        glideClock.Reset();
        StartRebound();
    }

    private void StartRebound()
    {
        reboundFrom = scrollOffset;
        reboundTarget = Math.Max(0, Math.Min(scrollLimit, scrollOffset));
        if (reboundFrom == reboundTarget)
        {
            reboundClock.Reset();
            panTimer.Stop();
        }
        else
        {
            reboundClock.Restart();
            panTimer.Start();
        }
    }

    private void Rebound()
    {
        double t = Math.Min(1, reboundClock.ElapsedMilliseconds / 270.0);
        double remaining = t == 1 ? 0 : (1 + 7 * t) * Math.Exp(-7 * t);
        SetScroll(reboundTarget + (int)Math.Round((reboundFrom - reboundTarget) * remaining));
        if (t == 1)
        {
            reboundClock.Reset();
            panTimer.Stop();
        }
    }

    private void PaintThreadInput()
    {
        int band = Scale(86);
        int height = band + Line.Span;
        var pixels = new int[surfaceWidth * height];
        for (int slot = 0; slot < visible.Count; slot++)
        {
            int start = ThreadStart(slot);
            int end = Math.Min(surfaceWidth, start + Scale(SpiderWidth));
            for (int x = Math.Max(0, start); x < end; x++)
            {
                int topRow = DepthAt(x) - Line.MinimumDepth;
                for (int y = topRow; y < topRow + band; y++)
                    pixels[y * surfaceWidth + x] = 0x01000000;
            }
        }
        using (Bitmap surface = RasterPixels.Create(pixels, surfaceWidth, height))
            threadInput.Present(surface, new Point(left, top + Line.MinimumDepth));
    }

    private int FindSlot(Point point)
    {
        for (int i = 0; i < visible.Count; i++)
        {
            var body = new Rectangle(SlotX(i) + CardTug(i).X, CardDepth(i), Scale(CardWidth), Scale(CardHeight));
            if (body.Contains(point) && !detached.Contains(visible[i])) return i;
        }
        return -1;
    }

    private void RenderCards(Bitmap threadSurface)
    {
        int upper = CardSurfaceTop;
        int height = Scale(CardHeight) + VerticalStretchRoom + Line.MaximumDepth - upper;
        using (var surface = new Bitmap(surfaceWidth, height,
            PixelFormat.Format32bppPArgb))
        {
            using (Graphics graphics = CreateGraphics(surface))
            {
                for (int i = 0; i < visible.Count; i++)
                {
                    ClipItem item = visible[i];
                    if (detached.Contains(item)) continue;
                    Rectangle body = new Rectangle(SlotX(i) + CardTug(i).X, CardDepth(i) - upper,
                        Scale(CardWidth), Scale(CardHeight));
                    if (body.Right <= 0 || body.Left >= surfaceWidth) continue;
                    graphics.DrawImageUnscaled(cardFaces[i], body.Location);
                    if (menuItem == item) DrawMenuButton(graphics, body.Location, true);
                    // At the card's ring the end of the thread is in front of the card face.
                    int threadOffset = Scale(CardTop) + upper - Line.MinimumDepth;
                    Rectangle source = body;
                    source.Offset(0, threadOffset);
                    source.Intersect(new Rectangle(Point.Empty, threadSurface.Size));
                    if (source.Width > 0 && source.Height > 0)
                    {
                        Rectangle destination = source;
                        destination.Offset(0, -threadOffset);
                        graphics.DrawImage(threadSurface, destination, source, GraphicsUnit.Pixel);
                    }
                }
            }
            cards.Present(surface, new Point(left, top + Scale(CardTop) + upper));
        }
    }

    private static Graphics CreateGraphics(Bitmap surface)
    {
        Graphics graphics = Graphics.FromImage(surface);
        graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
        graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
        graphics.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
        return graphics;
    }

    private static void DrawAsset(Graphics graphics, Image asset, Rectangle bounds, bool whiten = false)
    {
        using (var edges = new ImageAttributes())
        {
            edges.SetWrapMode(WrapMode.TileFlipXY);
            if (whiten)
                edges.SetColorMatrix(new ColorMatrix { Matrix00 = 1.01f, Matrix11 = 1.05f, Matrix22 = 1.01f });
            graphics.DrawImage(asset, bounds, 0, 0, asset.Width, asset.Height, GraphicsUnit.Pixel, edges);
        }
    }

    private static string ThreadKey(ClipItem item)
    {
        return item.Fingerprint ?? item.FilePath ?? item.Text ?? string.Empty;
    }

    private sealed class SpiderPlacement
    {
        public Rectangle Body;
        public Point? Anchor;
    }

    private int[] HangSpiders(string key, int[] pixels)
    {
        if (whiteSpider == null) return pixels;
        int width = Scale(SpiderWidth);
        int height = ThreadHeight;
        var random = new Random(ThreadWeb.Seed(key) ^ 0x21e00471);
        int count = random.Next(1, 4);
        var placed = new List<SpiderPlacement>();
        int margin = Scale(19);
        for (int attempt = 0; placed.Count < count && attempt < 500; attempt++)
        {
            int pose = random.Next(3);
            int x = random.Next(margin, width - margin);
            int y = pose == 0 ? 0 : random.Next(Scale(14), Scale(85));
            int pixel = pixels[y * width + x];
            if (pose != 0 && (((uint)pixel >> 24) < 190 || (pixel & 255) < 150)) continue;
            int size = Scale(random.Next(21, 35));
            int bodyHeight = size * whiteSpider.Height / whiteSpider.Width;
            int silkLength = pose == 2 ? 0 : Scale(random.Next(8, 27));
            int bodyTop = pose == 2 ? y - bodyHeight / 2 : y + silkLength;
            var bounds = new Rectangle(x - size / 2, bodyTop, size, bodyHeight);
            if (bounds.Top < 0 || bounds.Bottom > height - Scale(8)) continue;
            if (pose != 2 && HasSilkUnderBody(bounds, pixels, width)) continue;
            var spacing = bounds;
            spacing.Inflate(Scale(5), Scale(4));
            if (placed.Any(previous => previous.Body.IntersectsWith(spacing))) continue;
            placed.Add(new SpiderPlacement
            {
                Body = bounds,
                Anchor = pose == 2 ? (Point?)null : new Point(x, y)
            });
        }
        if (placed.Count == 0) return pixels;

        using (Bitmap surface = RasterPixels.Create(pixels, width, height))
        {
            using (Graphics graphics = CreateGraphics(surface))
            using (var silk = new Pen(Color.White, dpi / 96f))
            {
                graphics.SmoothingMode = SmoothingMode.AntiAlias;
                foreach (SpiderPlacement item in placed)
                {
                    if (item.Anchor.HasValue)
                    {
                        Point attachment = item.Anchor.Value;
                        graphics.DrawLine(silk, attachment.X, attachment.Y, attachment.X, item.Body.Top + 1);
                    }
                    DrawAsset(graphics, whiteSpider, item.Body);
                }
            }
            return RasterPixels.Read(surface);
        }
    }

    private static bool HasSilkUnderBody(Rectangle bounds, int[] pixels, int width)
    {
        int overlaps = 0;
        for (int row = 1; row <= 3; row++)
        for (int column = 1; column <= 3; column++)
        {
            int x = bounds.Left + bounds.Width * column / 4;
            int y = bounds.Top + bounds.Height * row / 4;
            if (((uint)pixels[y * width + x] >> 24) > 120) overlaps++;
        }
        return overlaps >= 2;
    }

    private Bitmap PaintThreads()
    {
        int spriteWidth = Scale(SpiderWidth);
        int spriteHeight = ThreadHeight;
        int height = spriteHeight + Line.Span + VerticalStretchRoom;
        var pixels = new int[surfaceWidth * height];
        for (int slot = 0; slot < visible.Count; slot++)
        {
            int start = ThreadStart(slot);
            int firstColumn = Math.Max(0, start);
            int lastColumn = Math.Min(surfaceWidth, start + spriteWidth);
            if (firstColumn >= lastColumn) continue;
            int[] sprite = threadSprites[slot].ForPalette(inkAmount);
            int extension = ThreadExtension(slot);
            int horizontal = ThreadTipX(slot) - SlotCenter(slot);
            int rows = spriteHeight + extension;
            // Keep the upper anchors attached to the cable while the lower silk follows the card.
            if (extension != 0 || horizontal != 0)
                sprite = StretchThread(sprite, spriteWidth, spriteHeight, rows, Scale(62), horizontal);
            for (int column = firstColumn; column < lastColumn; column++)
            {
                // Sample the fractional displacement, with a small overlap under the white line.
                float depth = Math.Max(0, Line.ExactDepthAt(left - screenBounds.Left + column) - Line.MinimumDepth - 0.65f);
                int row = (int)depth;
                float fraction = depth - row;
                int previous = 0;
                int index = column - start;
                for (int y = 0; y < rows; y++, index += spriteWidth)
                {
                    int current = sprite[index];
                    pixels[(row + y) * surfaceWidth + column] = ThreadWeb.Blend(current, previous, fraction);
                    previous = current;
                }
                if (fraction > 0 && row + rows < height)
                    pixels[(row + rows) * surfaceWidth + column] = ThreadWeb.Blend(0, previous, fraction);
            }
        }

        return RasterPixels.Create(pixels, surfaceWidth, height);
    }

    private static int[] StretchThread(int[] source, int width, int sourceRows, int targetRows, int anchor, int horizontal)
    {
        var result = new int[width * targetRows];
        Array.Copy(source, result, width * anchor);
        float step = (sourceRows - 1 - anchor) / (float)(targetRows - 1 - anchor);
        for (int y = anchor; y < targetRows; y++)
        {
            float sample = Math.Min(sourceRows - 1, anchor + (y - anchor) * step);
            int row = (int)sample;
            int next = Math.Min(sourceRows - 1, row + 1);
            double progress = (y - anchor) / (double)(targetRows - 1 - anchor);
            double slide = horizontal * progress * progress * (3 - 2 * progress);
            int shift = (int)Math.Floor(slide);
            float fraction = (float)(slide - shift);
            for (int x = 0; x < width; x++)
            {
                int from = x - shift;
                int pixel = SampleThreadColumn(source, width, row, next, from, sample - row);
                if (fraction > 0)
                    pixel = ThreadWeb.Blend(pixel, SampleThreadColumn(source, width, row, next, from - 1, sample - row), fraction);
                result[y * width + x] = pixel;
            }
        }
        return result;
    }

    private static int SampleThreadColumn(int[] source, int width, int row, int next, int x, float blend)
    {
        if (x < 0 || x >= width) return 0;
        return ThreadWeb.Blend(source[row * width + x], source[next * width + x], blend);
    }

    private void DrawCard(Graphics graphics, ClipItem item)
    {
        var background = new Rectangle(0, 0, Scale(CardWidth), Scale(CardHeight));
        if (card != null)
            DrawAsset(graphics, card, background, item.ArchivedAtUtc.HasValue);
        else
            graphics.FillRectangle(Brushes.White, background);

        if (item.IsHint) DrawHintSpiders(graphics, item.Fingerprint);
        else DrawMenuButton(graphics, Point.Empty, false);
        DrawCardSpider(graphics, ThreadKey(item));

        bool hasName = !string.IsNullOrWhiteSpace(item.Name);
        bool hasNote = !string.IsNullOrWhiteSpace(item.Note);
        int contentTop = item.IsHint ? 36 : hasName ? 75 : 55;
        int contentBottom = item.IsHint ? 252 : hasNote ? 231 : 273;
        var content = new Rectangle(Scale(18), Scale(contentTop), Scale(CardWidth - 36),
            Scale(contentBottom) - Scale(contentTop));
        if (item.IsImage) DrawImagePreview(graphics, item, content);
        using (var font = new Font("Microsoft YaHei UI", Scale(16), GraphicsUnit.Pixel))
        using (var titleFont = new Font(font, FontStyle.Bold))
        using (var noteFont = new Font("Microsoft YaHei UI", Scale(13), GraphicsUnit.Pixel))
        using (var textBrush = new SolidBrush(CardStyle.Text))
        using (var labelBrush = new SolidBrush(Color.FromArgb(191, 42, 48)))
        using (var format = new StringFormat { Trimming = StringTrimming.EllipsisWord })
        using (var singleLine = new StringFormat
        {
            Trimming = StringTrimming.EllipsisCharacter,
            FormatFlags = StringFormatFlags.NoWrap
        })
        {
            if (hasName)
                graphics.DrawString(item.Name, titleFont, textBrush,
                    new Rectangle(Scale(18), Scale(51), content.Width, Scale(21)), singleLine);
            if (!item.IsImage)
            {
                string text = item.Text.Length > 600 ? item.Text.Substring(0, 600) + "…" : item.Text;
                if (item.IsHint)
                {
                    using (var hintFont = new Font(font.FontFamily, Scale(14), GraphicsUnit.Pixel))
                        DrawHintInstructions(graphics, text, hintFont, textBrush, content, format);
                }
                else graphics.DrawString(text, font, textBrush, content, format);
            }
            if (hasNote)
                graphics.DrawString(item.Note, noteFont, textBrush,
                    new Rectangle(Scale(18), Scale(241), content.Width, Scale(32)), format);
            string type = item.IsHint ? "提示" : item.ArchivedAtUtc.HasValue ? "归档" : item.IsImage ? "截图" : "文本";
            graphics.DrawString(type, font, labelBrush, Scale(22), Scale(290));
            if (hasNote) graphics.DrawString("备注", font, labelBrush, Scale(102), Scale(290));
            if (!item.IsHint)
                graphics.DrawString(item.Time.ToString("HH:mm"), font, labelBrush, Scale(180), Scale(290));
        }
    }

    private void DrawHintInstructions(Graphics graphics, string text, Font font, Brush brush,
        Rectangle bounds, StringFormat format)
    {
        float y = bounds.Top;
        foreach (string paragraph in text.Split('\n'))
        {
            float height = graphics.MeasureString(paragraph, font, bounds.Width, format).Height;
            graphics.DrawString(paragraph, font, brush, new RectangleF(bounds.Left, y, bounds.Width, height + 1), format);
            y += height + Scale(2);
        }
    }

    private void DrawCardSpider(Graphics graphics, string key)
    {
        if (cardSpider == null) return;
        var random = new Random(ThreadWeb.Seed(key) ^ 0x3487bb2f);
        if (random.Next(4) != 0) return;

        int width = Scale(random.Next(21, 27));
        int height = width * cardSpider.Height / cardSpider.Width;
        int x = Scale(random.Next(CardWidth - 75, CardWidth - 51));
        int y = Scale(random.Next(14, 26));
        DrawAsset(graphics, cardSpider, new Rectangle(x, y, width, height));
    }

    private void DrawHintSpiders(Graphics graphics, string seed)
    {
        if (whiteSpider == null) return;
        var random = new Random(ThreadWeb.Seed(seed));
        int count = random.Next(2, 5);
        int spacing = (CardWidth - 48) / count;
        using (var tint = new ImageAttributes())
        {
            tint.SetWrapMode(WrapMode.TileFlipXY);
            tint.SetColorMatrix(new ColorMatrix
            {
                Matrix00 = -0.74f, Matrix11 = -0.82f, Matrix22 = -0.79f,
                Matrix40 = 0.94f, Matrix41 = 0.90f, Matrix42 = 0.94f
            });
            for (int i = 0; i < count; i++)
            {
                int size = Scale(random.Next(16, 25));
                int x = Scale(24 + i * spacing + random.Next(3, spacing - 23));
                int y = Scale(random.Next(252, 263));
                var body = new Rectangle(x, y, size, size * whiteSpider.Height / whiteSpider.Width);
                graphics.DrawImage(whiteSpider, body, 0, 0, whiteSpider.Width, whiteSpider.Height, GraphicsUnit.Pixel, tint);
            }
        }
    }

    private static void DrawImagePreview(Graphics graphics, ClipItem item, Rectangle content)
    {
        try
        {
            using (Image image = Image.FromFile(item.FilePath))
            {
                double scale = Math.Min((double)content.Width / image.Width, (double)content.Height / image.Height);
                int width = Math.Max(1, (int)Math.Round(image.Width * scale));
                int height = Math.Max(1, (int)Math.Round(image.Height * scale));
                DrawAsset(graphics, image, new Rectangle(content.X + (content.Width - width) / 2,
                    content.Y + (content.Height - height) / 2, width, height));
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        catch (ArgumentException) { }
        catch (ExternalException) { }
        catch (OutOfMemoryException) { }
    }

    private void OnCardMouseDown(object sender, MouseEventArgs e)
    {
        if ((e.Button != MouseButtons.Left && e.Button != MouseButtons.Right) || dragging || handlingCardAction) return;
        var point = new Point(e.X, e.Y + CardSurfaceTop);
        int slot = FindSlot(point);
        if (slot < 0) return;
        StopGlide();
        if (InteractionStarted != null) InteractionStarted();
        if (e.Button != MouseButtons.Left || visible[slot].IsHint) return;
        pressedSlot = slot;
        cardPressPoint = cards.PointToScreen(e.Location);
        cardGrabPoint = point - new Size(SlotX(slot), CardDepth(slot));

        Rectangle button = MenuButtonBounds();
        button.Offset(SlotX(pressedSlot), CardDepth(pressedSlot));
        if (!button.Contains(point))
        {
            cards.Capture = true;
            return;
        }
        ClipItem item = visible[pressedSlot];
        pressedSlot = -1;
        cards.Capture = false;
        OpenCardMenu(item, new Rectangle(left + button.Left, top + Scale(CardTop) + button.Top,
            button.Width, button.Height));
    }

    private Rectangle MenuButtonBounds() { return new Rectangle(Scale(18), Scale(9), Scale(31), Scale(25)); }

    private void DrawMenuButton(Graphics graphics, Point origin, bool expanded)
    {
        Rectangle button = MenuButtonBounds();
        button.Offset(origin);
        CardStyle.PaintButton(graphics, button, dpi, false);
        int x = button.Left + button.Width / 2;
        int y = button.Top + button.Height / 2;
        int direction = expanded ? -1 : 1;
        using (var pen = new Pen(CardStyle.Outline, Math.Max(1, Scale(1))) { LineJoin = LineJoin.Round })
        {
            graphics.DrawLines(pen, new[]
            {
                new Point(x - Scale(5), y - direction * Scale(2)),
                new Point(x, y + direction * Scale(3)),
                new Point(x + Scale(5), y - direction * Scale(2))
            });
        }
        graphics.SmoothingMode = SmoothingMode.None;
    }

    private void OpenCardMenu(ClipItem item, Rectangle button)
    {
        if (menu != null)
        {
            bool same = menuItem == item;
            menu.Close();
            if (same) return;
        }

        var popup = new CardMenu(dpi, new Point(button.Left, button.Bottom + Scale(3)), item.ArchivedAtUtc.HasValue,
            delegate (CardAction action)
        {
            handlingCardAction = true;
            menu.Close();
            cards.BeginInvoke((MethodInvoker)delegate
            {
                try
                {
                    if (CardActionRequested != null) CardActionRequested(item, action);
                }
                finally { handlingCardAction = false; }
            });
        });
        menu = popup;
        menuItem = item;
        popup.ToggleBounds = button;
        popup.FormClosed += delegate
        {
            menu = null;
            menuItem = null;
            RedrawCards();
            if (DragEnded != null) DragEnded(this, EventArgs.Empty);
        };
        popup.Show(cards);
        RedrawCards();
    }

    private void OnCardMouseMove(object sender, MouseEventArgs e)
    {
        if (pressedSlot < 0 || e.Button != MouseButtons.Left || dragging) return;
        TrackCardPull(cards.PointToScreen(e.Location));
    }

    private void TrackCardPull(Point cursor)
    {
        if (pressedSlot < 0 || dragging) return;
        int dx = cursor.X - cardPressPoint.X;
        int dy = cursor.Y - cardPressPoint.Y;
        Size threshold = SystemInformation.DragSize;
        if (Math.Abs(dx) <= threshold.Width / 2 && Math.Abs(dy) <= threshold.Height / 2)
        {
            cardPullTimer.Stop();
            cardPullClock.Reset();
            SetCardPull(Point.Empty);
            return;
        }

        double distance = Math.Sqrt((double)dx * dx + (double)dy * dy);
        double follow = Math.Min(0.85, Scale(CardPullTravel) / distance);
        SetCardPull(new Point((int)Math.Round(dx * follow), (int)Math.Round(dy * follow)));
        if (pressedSlot < 0) return;
        if (!cardPullClock.IsRunning) cardPullClock.Start();
        if (distance < Scale(CardReleaseTravel))
        {
            cardPullTimer.Stop();
            return;
        }
        if (cardPullClock.ElapsedMilliseconds < CardPullMinimumMilliseconds)
        {
            cardPullTimer.Start();
            return;
        }

        int slot = pressedSlot;
        Point grabPoint = cardGrabPoint;
        var extension = new Point(cardPull.X, ThreadExtension(slot));
        ResetCardPress(repaint: false);
        cards.Capture = false;
        DragCard(slot, grabPoint, extension);
    }

    private void SetCardPull(Point pull)
    {
        if (pull == cardPull) return;
        cardPull = pull;
        PaintSuspension();
    }

    private void ResetCardPress(bool repaint)
    {
        pressedSlot = -1;
        cardPullTimer.Stop();
        cardPullClock.Reset();
        if (repaint) SetCardPull(Point.Empty);
        else cardPull = Point.Empty;
    }

    private static DataObject CreateDragData(ClipItem item, Bitmap image)
    {
        var data = new DataObject();
        if (item.IsImage)
        {
            var files = new System.Collections.Specialized.StringCollection();
            files.Add(item.FilePath);
            data.SetFileDropList(files);
            data.SetImage(image);
        }
        else
        {
            data.SetText(item.Text, TextDataFormat.UnicodeText);
        }
        return data;
    }

    private void DragCard(int slot, Point grabPoint, Point extension)
    {
        ClipItem item = visible[slot];
        DragDropEffects result = DragDropEffects.None;
        dragging = true;
        panTimer.Stop();
        glideClock.Reset();
        reboundClock.Reset();
        try
        {
            using (Bitmap image = item.IsImage ? new Bitmap(item.FilePath) : null)
            {
                DataObject data = CreateDragData(item, image);
                result = DragPreview(slot, data, cardFaces[slot], grabPoint, extension);
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        catch (ArgumentException) { }
        catch (ExternalException) { }
        catch (OutOfMemoryException) { } // GDI+ also reports this for an invalid image file.
        finally
        {
            dragging = false;
            bool reattached = result == DragDropEffects.None && ReattachCard(slot);
            StartRebound();
            StartSuspension(deferPaint: !reattached);
            if (DragEnded != null) DragEnded(this, EventArgs.Empty);
        }
    }

    private void BeginCardDeparture(int slot, Point extension)
    {
        ClipItem item = visible[slot];
        arrivals.Remove(item);
        detached.Add(item);
        long started = arrivalClock.ElapsedMilliseconds - ReleaseFirstFrameMilliseconds;
        departures[item] = new CardDeparture(started, loads[slot], extension);
        UpdateDepartures();
        StartSuspension();
    }

    private DragDropEffects DragPreview(int slot, DataObject data, Bitmap face, Point grabPoint, Point extension)
    {
        int width = Scale(EnvelopeWidth);
        int height = Scale(EnvelopeHeight);
        using (var ghost = new LayeredWindow(true))
        using (var envelope = new Bitmap(width, height, PixelFormat.Format32bppPArgb))
        using (var tracking = new Timer { Interval = 16 })
        {
            DrawEnvelope(envelope);
            // Present the first recoil frame in the same mouse update that detaches the card.
            BeginCardDeparture(slot, extension);
            bool clearedThread = false;
            Rectangle bounds = PreviewBounds(slot, Cursor.Position, grabPoint, envelope.Size, face.Size, false, ref clearedThread);
            ghost.Present(bounds.Size == face.Size ? face : envelope, bounds.Location);
            ghost.Show();
            ghost.Raise();

            Action refresh = delegate
            {
                Rectangle next = PreviewBounds(slot, Cursor.Position, grabPoint, envelope.Size, face.Size,
                    bounds.Size == face.Size, ref clearedThread);
                if (next.Size != bounds.Size)
                {
                    ghost.Present(next.Size == face.Size ? face : envelope, next.Location);
                }
                else if (next.Location != bounds.Location)
                {
                    ghost.MoveTo(next.Location);
                }
                bounds = next;
            };
            GiveFeedbackEventHandler follow = delegate { refresh(); };
            QueryContinueDragEventHandler dock = delegate (object sender, QueryContinueDragEventArgs e)
            {
                Rectangle position = EnvelopeBounds(Cursor.Position, grabPoint, envelope.Size, face.Size);
                DockOnRelease(slot, position, bounds.Size == face.Size, e);
            };
            tracking.Tick += delegate { refresh(); };
            cards.GiveFeedback += follow;
            cards.QueryContinueDrag += dock;
            tracking.Start();
            try { return cards.DoDragDrop(data, DragDropEffects.Copy); }
            finally
            {
                cards.GiveFeedback -= follow;
                cards.QueryContinueDrag -= dock;
            }
        }
    }

    private Rectangle PreviewBounds(int slot, Point cursor, Point grabPoint, Size envelope, Size face,
        bool showingCard, ref bool clearedThread)
    {
        Rectangle bounds = EnvelopeBounds(cursor, grabPoint, envelope, face);
        bool touching = TouchesThread(slot, bounds, showingCard);
        if (!touching) clearedThread = true;
        // An envelope still overlapping its original tip has not returned to it yet.
        return clearedThread && touching
            ? new Rectangle(cursor - new Size(grabPoint), face)
            : bounds;
    }

    private static Rectangle EnvelopeBounds(Point cursor, Point grabPoint, Size envelope, Size face)
    {
        var grip = new Size(grabPoint.X * envelope.Width / face.Width, grabPoint.Y * envelope.Height / face.Height);
        return new Rectangle(cursor - grip, envelope);
    }

    private void DockOnRelease(int slot, Rectangle envelope, bool showingCard, QueryContinueDragEventArgs e)
    {
        if (e.EscapePressed || (e.KeyState & 1) != 0 || !TouchesThread(slot, envelope, showingCard)) return;
        e.Action = DragAction.Cancel; // The source reattaches instead of delivering an external drop.
    }

    private bool TouchesThread(int slot, Rectangle envelope, bool alreadyTouching)
    {
        if (threadArtwork == null) return false;
        int tolerance = Scale(alreadyTouching ? 7 : 3);
        envelope.Inflate(tolerance, tolerance);
        int tip = ThreadTipX(slot);
        int x = left + tip;
        int tipY = top + DepthAt(tip) + ThreadExtension(slot) + ThreadHeight - Scale(1);
        return envelope.Contains(x, tipY);
    }

    private static void DrawEnvelope(Bitmap surface)
    {
        using (Graphics graphics = CreateGraphics(surface))
        using (var body = new GraphicsPath())
        using (var flap = new GraphicsPath())
        using (var paper = new SolidBrush(Color.FromArgb(254, 245, 254)))
        using (var outline = new Pen(Color.FromArgb(39, 6, 6), 2.25f) { LineJoin = LineJoin.Round })
        using (var seams = new Pen(Color.FromArgb(122, 76, 81), 1.5f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
        {
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            graphics.ScaleTransform((float)surface.Width / EnvelopeWidth, (float)surface.Height / EnvelopeHeight);
            const int inset = 2;
            const int corner = 24;
            int rightCorner = EnvelopeWidth - inset - corner;
            int bottomCorner = EnvelopeHeight - inset - corner;
            body.AddArc(inset, inset, corner, corner, 180, 90);
            body.AddArc(rightCorner, inset, corner, corner, 270, 90);
            body.AddArc(rightCorner, bottomCorner, corner, corner, 0, 90);
            body.AddArc(inset, bottomCorner, corner, corner, 90, 90);
            body.CloseFigure();
            graphics.FillPath(paper, body);

            graphics.SetClip(body);
            graphics.DrawLine(seams, 5, 116, 63, 52);
            graphics.DrawLine(seams, 191, 116, 133, 52);
            flap.AddLine(5, 7, 86, 66);
            flap.AddBezier(86, 66, 94, 72, 102, 72, 110, 66);
            flap.AddLine(110, 66, 191, 7);
            graphics.DrawPath(outline, flap);
            graphics.ResetClip();
            graphics.DrawPath(outline, body);
        }
    }

    public void Dispose()
    {
        if (menu != null) menu.Close();
        if (threadMenu != null) threadMenu.Close();
        suspensionTimer.Dispose();
        panTimer.Dispose();
        cardPullTimer.Dispose();
        ClearCardFaces();
        cards.Dispose();
        threads.Dispose();
        threadInput.Dispose();
        recallSpider.Dispose();
        if (threadSurface != null) threadSurface.Dispose();
        if (card != null) card.Dispose();
        if (threadArtwork != null) threadArtwork.Dispose();
        if (whiteSpider != null) whiteSpider.Dispose();
        if (cardSpider != null) cardSpider.Dispose();
    }

    private void RedrawCards()
    {
        if (threadSurface != null && visible.Count > 0) RenderCards(threadSurface);
    }

    private void ClearCardFaces()
    {
        foreach (Bitmap face in cardFaces) face.Dispose();
        cardFaces.Clear();
    }
}

internal sealed class NoticeStack : LayeredWindow
{
    private const int LifetimeMilliseconds = 2400;

    private sealed class Notice
    {
        public readonly string Text;
        public readonly long ExpiresAt;
        public readonly bool Informational;

        public Notice(string text, long expiresAt, bool informational)
        {
            Text = text;
            ExpiresAt = expiresAt;
            Informational = informational;
        }
    }

    private readonly List<Notice> notices = new List<Notice>();
    private Rectangle drawnWorkArea;
    private int drawnDpi;

    public NoticeStack() : base(true)
    {
        TopMost = true;
    }

    public void Add(string text, long now, Rectangle workArea, int dpi, bool informational = false)
    {
        RemoveExpired(now);
        notices.Add(new Notice(text, now + LifetimeMilliseconds, informational));
        DrawStack(workArea, dpi);
    }

    public void Update(long now, Rectangle workArea, int dpi)
    {
        if (notices.Count == 0) return;
        if (notices[0].ExpiresAt > now && drawnWorkArea == workArea && drawnDpi == dpi) return;
        RemoveExpired(now);
        DrawStack(workArea, dpi);
    }

    public void Clear()
    {
        notices.Clear();
        Hide();
    }

    private void RemoveExpired(long now)
    {
        while (notices.Count > 0 && notices[0].ExpiresAt <= now)
            notices.RemoveAt(0);
    }

    private void DrawStack(Rectangle workArea, int dpi)
    {
        drawnWorkArea = workArea;
        drawnDpi = dpi;
        int margin = DpiPixels.Scale(16, dpi);
        int gap = DpiPixels.Scale(8, dpi);
        int height = DpiPixels.Scale(54, dpi);
        int width = Math.Min(DpiPixels.Scale(284, dpi), workArea.Width - 2 * margin);
        int count = Math.Min(notices.Count, (workArea.Height - 2 * margin + gap) / (height + gap));
        if (count <= 0 || width < DpiPixels.Scale(100, dpi))
        {
            Hide();
            return;
        }

        int stackHeight = count * (height + gap) - gap;
        using (var surface = new Bitmap(width, stackHeight, PixelFormat.Format32bppPArgb))
        using (Graphics graphics = Graphics.FromImage(surface))
        {
            DrawNotices(graphics, width, height, gap, count, dpi);
            Present(surface, new Point(workArea.Right - margin - width, workArea.Bottom - margin - stackHeight));
        }
        if (!Visible) Show();
    }

    private void DrawNotices(Graphics graphics, int width, int height, int gap, int count, int dpi)
    {
        using (var font = new Font("Microsoft YaHei UI", DpiPixels.Scale(16, dpi), GraphicsUnit.Pixel))
        using (var paper = new SolidBrush(CardStyle.Paper))
        using (var badge = new SolidBrush(CardStyle.Hover))
        using (var glyph = new SolidBrush(CardStyle.Accent))
        using (var text = new SolidBrush(CardStyle.Text))
        using (var border = new Pen(CardStyle.Outline, Math.Max(1, DpiPixels.Scale(1, dpi))))
        using (var icon = new Pen(CardStyle.Accent, DpiPixels.Scale(2, dpi)))
        using (var line = new StringFormat { LineAlignment = StringAlignment.Center,
            Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
        {
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            graphics.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            icon.StartCap = icon.EndCap = LineCap.Round;
            icon.LineJoin = LineJoin.Round;
            int inset = DpiPixels.Scale(1, dpi);
            int radius = DpiPixels.Scale(13, dpi);
            int badgeSize = DpiPixels.Scale(26, dpi);
            int badgeX = DpiPixels.Scale(14, dpi);
            int textX = DpiPixels.Scale(50, dpi);
            for (int index = 0; index < count; index++)
            {
                Notice notice = notices[notices.Count - count + index];
                int y = index * (height + gap);
                var body = new Rectangle(inset, y + inset, width - 2 * inset, height - 2 * inset);
                using (GraphicsPath shape = CardStyle.Rounded(body, radius))
                {
                    graphics.FillPath(paper, shape);
                    graphics.DrawPath(border, shape);
                }

                int centerY = y + height / 2;
                graphics.FillEllipse(badge, badgeX, centerY - badgeSize / 2, badgeSize, badgeSize);
                if (notice.Informational)
                {
                    int centerX = badgeX + badgeSize / 2;
                    int dot = DpiPixels.Scale(3, dpi);
                    graphics.FillEllipse(glyph, centerX - dot / 2, centerY - DpiPixels.Scale(8, dpi), dot, dot);
                    graphics.DrawLine(icon, centerX, centerY - DpiPixels.Scale(2, dpi), centerX, centerY + DpiPixels.Scale(6, dpi));
                }
                else
                {
                    graphics.DrawLines(icon, new[]
                    {
                        new Point(badgeX + DpiPixels.Scale(7, dpi), centerY),
                        new Point(badgeX + DpiPixels.Scale(11, dpi), centerY + DpiPixels.Scale(4, dpi)),
                        new Point(badgeX + DpiPixels.Scale(19, dpi), centerY - DpiPixels.Scale(5, dpi))
                    });
                }
                graphics.DrawString(notice.Text, font, text,
                    new Rectangle(textX, y, width - textX - badgeX, height), line);
            }
        }
    }
}

internal class LayeredWindow : Form
{
    private readonly bool clickThrough;

    public LayeredWindow(bool clickThrough)
    {
        this.clickThrough = clickThrough;
        Icon = Program.Logo;
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        AutoScaleMode = AutoScaleMode.None;
        StartPosition = FormStartPosition.Manual;
    }

    protected override bool ShowWithoutActivation { get { return true; } }

    public void Raise(bool frontOfNormalWindows = false)
    {
        const uint positionOnly = 0x0013; // Keep size, location, and activation.
        if (frontOfNormalWindows)
        {
            SetWindowPos(Handle, new IntPtr(-1), 0, 0, 0, 0, positionOnly);
            // Leaving the topmost band places this surface above other normal windows.
            SetWindowPos(Handle, new IntPtr(-2), 0, 0, 0, 0, positionOnly);
        }
        else SetWindowPos(Handle, IntPtr.Zero, 0, 0, 0, 0, positionOnly);
    }

    public void MoveTo(Point point)
    {
        SetWindowPos(Handle, IntPtr.Zero, point.X, point.Y, 0, 0, 0x0015);
    }

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr window, IntPtr insertAfter,
        int x, int y, int width, int height, uint flags);

    protected override CreateParams CreateParams
    {
        get
        {
            CreateParams parameters = base.CreateParams;
            parameters.ExStyle |= 0x80000 | 0x80; // Layered tool window.
            if (clickThrough) parameters.ExStyle |= 0x8000000 | 0x20; // No activation, mouse pass-through.
            return parameters;
        }
    }

    public void Present(Bitmap surface, Point position)
    {
        Bounds = new Rectangle(position, surface.Size);
        IntPtr dc = CreateCompatibleDC(IntPtr.Zero);
        if (dc == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            IntPtr bitmap = surface.GetHbitmap(Color.FromArgb(0));
            try
            {
                IntPtr previous = SelectObject(dc, bitmap);
                if (previous == IntPtr.Zero || previous == new IntPtr(-1))
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                try
                {
                    Size size = surface.Size;
                    Point origin = Point.Empty;
                    var blend = new BlendFunction { Opacity = 255, AlphaFormat = 1 };
                    if (!UpdateLayeredWindow(Handle, IntPtr.Zero, ref position, ref size, dc,
                        ref origin, 0, ref blend, 2))
                        throw new Win32Exception(Marshal.GetLastWin32Error());
                }
                finally { SelectObject(dc, previous); }
            }
            finally { DeleteObject(bitmap); }
        }
        finally { DeleteDC(dc); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BlendFunction
    {
        public byte BlendOp;
        public byte BlendFlags;
        public byte Opacity;
        public byte AlphaFormat;
    }

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern IntPtr SelectObject(IntPtr dc, IntPtr value);
    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr value);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UpdateLayeredWindow(IntPtr window, IntPtr destinationDc, ref Point position,
        ref Size size, IntPtr sourceDc, ref Point origin, int colorKey, ref BlendFunction blend, int flags);
}
