using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Windows.Forms;

namespace DiD;

/// <summary>What the Settings window starts from.</summary>
/// <param name="MountedDrive">The photos drive's letter now, or null when no device is mounted.</param>
/// <param name="MountedAppsDrive">The apps drive's letter now, or null.</param>
/// <param name="Kind">The mounted device's kind ("iPad"), or null when none is mounted.</param>
/// <param name="DefenderExcluded">The drives ("P:\") DiD has had Microsoft Defender exclude, or null to read DiD's
/// record of them (<see cref="DefenderExclusion.Current"/>).</param>
internal sealed record SettingsState(Settings Saved, string LogDir, bool StartWithWindows, bool TraceOn,
    string? MountedDrive, string? MountedAppsDrive, string? Kind = null, IReadOnlyList<string>? DefenderExcluded = null);

/// <summary>What the user saved. <see cref="MoveLogs"/> answers "move the existing logs?" when the folder changed.</summary>
internal sealed record SettingsChange(Settings Settings, bool StartWithWindows, bool TraceOn, bool MoveLogs);

/// <summary>
/// DiD's Settings window, which is also its About box. The cat sits by the photos drive letter,
/// captioned with the path photos will have, which follows the letter as it is changed.
/// </summary>
internal sealed class SettingsForm : Form
{
    private const string WebSite = "https://dragyn.org";
    private const string SourceCode = "https://github.com/DragynX/iDryve";
    private const string WinFspSite = "https://github.com/winfsp/winfsp";
    private const string PhotoExample = "100APPLE\\IMG_0001.HEIC";
    private const int TextWidth = 440;

    private readonly SettingsState _state;
    private readonly Func<SettingsChange, IWin32Window, bool> _apply;
    private readonly Func<string> _now;
    private readonly HashSet<string> _ours;

    private readonly ComboBox _drive = DropDown();
    private readonly Label _photoPath = Wrapping();
    private readonly Label _driveNote = Wrapping();
    private readonly CheckBox _appsOn = new() { Text = "Apps' shared files on drive", AutoSize = true, Anchor = AnchorStyles.Left };
    private readonly ComboBox _appsDrive = DropDown();
    private readonly Label _appsNote = Wrapping();
    private readonly TextBox _logDir = new() { Width = 330, Anchor = AnchorStyles.Left | AnchorStyles.Right };
    private readonly CheckBox _startup = Check("Start iDryve when I sign in to Windows");
    private readonly CheckBox _animate = Check("Animate the tray icon while programs read the drives");
    private readonly CheckBox _trace = Check("Trace every read to a CSV in the log folder (diagnostics; off again when iDryve restarts)");
    private readonly CheckBox _defender = Check("For performance, exclude iDryve letter from Microsoft Defender");
    private readonly Label _defenderNote = Wrapping();
    /// <summary>The drives Defender excludes for DiD now, and the ones it will after Save (the letters the drives land on).</summary>
    private IReadOnlyList<string> _excluded;
    private List<string> _wanted = new();
    private readonly Label _nowLine = Wrapping();
    private readonly Func<IReadOnlyList<string>> _rates;
    private readonly Label _rateLines = Wrapping();
    private readonly TableLayoutPanel _root;
    /// <summary>The text under the version number, which wraps at the width of the window's widest row (OnLoad).</summary>
    private readonly List<Control> _aboutText = new();
    private readonly Timer _refresh = new() { Interval = 1000 };
    private const int RateRefreshSeconds = 5;
    private int _ticks;

    /// <param name="apply">Applies a change; false keeps the window open (the user cancelled a follow-up question).</param>
    /// <param name="now">The current status for the About part, e.g. "My iPhone on P:, apps on Q:. 64.0 GB free of 128.0 GB".</param>
    /// <param name="rates">The last copies' rates, newest first (<see cref="CopyRates.Lines"/>).</param>
    public SettingsForm(SettingsState state, Func<SettingsChange, IWin32Window, bool> apply, Func<string> now,
        Func<IReadOnlyList<string>> rates)
    {
        _state = state;
        _apply = apply;
        _now = now;
        _rates = rates;
        _ours = new HashSet<string>(new[] { state.MountedDrive, state.MountedAppsDrive }.OfType<string>());
        _excluded = state.DefenderExcluded ?? DefenderExclusion.Current();

        Text = "iDryve Settings";
        Font = SystemFonts.MessageBoxFont ?? Font;
        AutoScaleDimensions = new SizeF(96f, 96f);
        AutoScaleMode = AutoScaleMode.Dpi;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        ShowInTaskbar = true;
        try
        {
            if (Icon.ExtractAssociatedIcon(Environment.ProcessPath ?? "") is Icon own) Icon = Own(own);
        }
        catch (Exception) { /* the default window icon will do */ }

        var root = _root = new TableLayoutPanel
        {
            ColumnCount = 1, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new Padding(14, 12, 14, 10),
        };
        // What iDryve stands for, above everything else.
        root.Controls.Add(new Label
        {
            Text = "iDryve (Dragyn iPhone Dryve)", AutoSize = true, Margin = new Padding(0, 0, 0, 10),
            Font = Own(new Font(Font.FontFamily, Font.Size * 1.5f, FontStyle.Bold)),
        });
        root.Controls.Add(DrivesPart());
        root.Controls.Add(LogPart());
        root.Controls.Add(_startup);
        root.Controls.Add(_animate);
        root.Controls.Add(_defender);
        _defenderNote.Margin = new Padding(20, 0, 3, 4);
        root.Controls.Add(_defenderNote);
        root.Controls.Add(_trace);
        root.Controls.Add(new Label
        {
            BorderStyle = BorderStyle.Fixed3D, Height = 2, Dock = DockStyle.Fill, Margin = new Padding(0, 10, 0, 8),
        });
        root.Controls.Add(AboutPart());
        root.Controls.Add(ButtonsPart());
        Controls.Add(root);

        ShowSaved();
        _drive.SelectedIndexChanged += (_, _) => UpdateNotes();
        _appsDrive.SelectedIndexChanged += (_, _) => UpdateNotes();
        _appsOn.CheckedChanged += (_, _) => UpdateNotes();
        _defender.CheckedChanged += (_, _) => UpdateNotes();
        UpdateNotes();
        _refresh.Tick += (_, _) =>
        {
            _nowLine.Text = "Now: " + _now();
            // Every 5 s; the Now line keeps its 1 s refresh.
            if (++_ticks % RateRefreshSeconds == 0) ShowRates();
        };
        _refresh.Start();
        FormClosed += (_, _) => _refresh.Dispose();
    }

    // The window's own fonts, icon and picture. A control does not dispose what is assigned to it, so without this
    // list each opening of Settings would leave these to the garbage collector's finalizers.
    private readonly List<IDisposable> _owned = new();

    private T Own<T>(T item) where T : IDisposable
    {
        _owned.Add(item);
        return item;
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing); // the controls first, then what they were drawing with
        if (!disposing) return;
        foreach (IDisposable item in _owned) item.Dispose();
        _owned.Clear();
    }

    private Control DrivesPart()
    {
        // Labels and lists start at the left edge, in line with the rows below; the cat sits in the top right corner,
        // pushed there by the stretching third column.
        var grid = new TableLayoutPanel { ColumnCount = 4, AutoSize = true, Dock = DockStyle.Fill, Margin = new Padding(0, 0, 0, 8) };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

        // Not "Photos drive": iDryve is for more than photos.
        grid.Controls.Add(new Label { Text = "Drive Letter", AutoSize = true, Anchor = AnchorStyles.Left }, 0, 0);
        grid.Controls.Add(_drive, 1, 0);
        grid.Controls.Add(_photoPath, 0, 1);
        grid.SetColumnSpan(_photoPath, 3);
        grid.Controls.Add(_driveNote, 0, 2);
        grid.SetColumnSpan(_driveNote, 3);

        if (Cat() is Image cat)
        {
            var picture = new PictureBox
            {
                Image = Own(cat), SizeMode = PictureBoxSizeMode.Zoom, Size = new Size(60, 65),
                Margin = new Padding(12, 2, 0, 0), Anchor = AnchorStyles.Top | AnchorStyles.Right,
            };
            grid.Controls.Add(picture, 3, 0);
            grid.SetRowSpan(picture, 3);
        }

        grid.Controls.Add(_appsOn, 0, 3);
        grid.Controls.Add(_appsDrive, 1, 3);
        grid.Controls.Add(_appsNote, 0, 4);
        grid.SetColumnSpan(_appsNote, 4);
        _appsOn.Margin = new Padding(3, 10, 3, 3);
        _appsDrive.Margin = new Padding(3, 10, 3, 3);
        return grid;
    }

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        // After Windows has scaled the window for the display, so these widths are in the display's pixels.
        // Both lists as wide as the longer one's longest entry, so "next free after photos" and the like show in full.
        int lists = Math.Max(_drive.Width, Math.Max(FullWidth(_drive), FullWidth(_appsDrive)));
        _drive.Width = _appsDrive.Width = lists;
        // The text under the version number wraps at the width of the window's widest row, not at TextWidth.
        _root.PerformLayout();
        int width = _root.GetColumnWidths()[0];
        foreach (Control text in _aboutText) text.MaximumSize = new Size(width - text.Margin.Horizontal, 0);
    }

    /// <summary>The width that shows a list's longest entry in full, with room for its drop-down arrow.</summary>
    private static int FullWidth(ComboBox list) =>
        list.Items.Cast<object>().Select(item => TextRenderer.MeasureText(item.ToString(), list.Font).Width)
            .DefaultIfEmpty(0).Max() + SystemInformation.VerticalScrollBarWidth + 4 * SystemInformation.Border3DSize.Width;

    private Control LogPart()
    {
        var row = new TableLayoutPanel { ColumnCount = 3, AutoSize = true, Margin = new Padding(0, 4, 0, 8) };
        var browse = new Button { Text = "Browse...", AutoSize = true };
        browse.Click += (_, _) => BrowseLogDir();
        row.Controls.Add(new Label { Text = "Log folder", AutoSize = true, Anchor = AnchorStyles.Left }, 0, 0);
        row.Controls.Add(_logDir, 1, 0);
        row.Controls.Add(browse, 2, 0);
        var hint = new Label { Text = "Browse to change location for logs.", AutoSize = true, Margin = new Padding(3, 0, 3, 3) };
        row.Controls.Add(hint, 1, 1);
        row.SetColumnSpan(hint, 2);
        return row;
    }

    private Control AboutPart()
    {
        var about = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false, Margin = new Padding(0),
        };
        about.Controls.Add(new Label
        {
            Text = $"iDryve {BuildInfo.VersionAndDate()}", AutoSize = true, Font = Own(new Font(Font, FontStyle.Bold)),
        });
        Label what = Wrapping();
        what.Text = $"Shows the camera roll of an {DeviceKind.Unknown}, and the files its apps share, as read-only drives.";
        about.Controls.Add(what);
        _nowLine.Text = "Now: " + _now();
        about.Controls.Add(_nowLine);

        Label ratesTitle = Wrapping();
        ratesTitle.Text = "Last observed data rates:";
        ratesTitle.Margin = new Padding(3, 6, 3, 2);
        about.Controls.Add(ratesTitle);
        _rateLines.Margin = new Padding(15, 0, 3, 2);
        ShowRates();
        about.Controls.Add(_rateLines);

        // GPLv3 section 0 "Appropriate Legal Notices": copyright, no warranty, the license and where to read it.
        about.Controls.Add(Links("Copyright (C) 2026 Dragyn Development. dragyn.org", new Padding(3, 6, 3, 2),
            ("dragyn.org", WebSite)));
        about.Controls.Add(Links(
            "iDryve is free software under the GNU GPL version 3, with no warranty. " +
            "Read the license, the source code or the third-party notices.", new Padding(3, 2, 3, 2),
            ("license", Path.Combine(AppContext.BaseDirectory, "LICENSE.txt")),
            ("source code", SourceCode),
            ("third-party notices", Path.Combine(AppContext.BaseDirectory, "THIRD-PARTY-NOTICES.txt"))));
        about.Controls.Add(Links("Uses WinFsp - Windows File System Proxy, Copyright (C) Bill Zissimopoulos.",
            new Padding(3, 2, 3, 3), ("WinFsp - Windows File System Proxy", WinFspSite)));
        _aboutText.AddRange(about.Controls.Cast<Control>().Skip(1)); // all but the version line
        return about;
    }

    /// <summary>A wrapping line in which each part is a link to its target, a web page or a file beside DiD.exe.</summary>
    private LinkLabel Links(string text, Padding margin, params (string Part, string Target)[] links)
    {
        var label = new LinkLabel { AutoSize = true, MaximumSize = new Size(TextWidth, 0), Margin = margin, Text = text };
        label.Links.Clear();
        foreach (var (part, target) in links)
            label.Links.Add(text.IndexOf(part, StringComparison.Ordinal), part.Length, target);
        label.LinkClicked += (_, e) =>
        {
            if (e.Link?.LinkData is string target) OpenWebSite(target);
        };
        return label;
    }

    private Control ButtonsPart()
    {
        var buttons = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Dock = DockStyle.Fill, Margin = new Padding(0, 10, 0, 0),
        };
        // Closed by hand: the window is modeless (TrayApp uses Show, not ShowDialog), and a button's DialogResult only
        // closes a modal one. Setting DialogResult here would leave Cancel and Esc doing nothing.
        var cancel = new Button { Text = "Cancel", AutoSize = true };
        cancel.Click += (_, _) => Close();
        var save = new Button { Text = "Save", AutoSize = true };
        save.Click += (_, _) => Save();
        buttons.Controls.Add(cancel);
        buttons.Controls.Add(save);
        AcceptButton = save;
        CancelButton = cancel;
        return buttons;
    }

    private void ShowSaved()
    {
        Settings s = _state.Saved;
        HashSet<char> used = MountSession.UsedLetters();
        foreach (string letter in Letters(s.Drive)) _drive.Items.Add(new LetterItem(letter, LetterNote(letter, used)));
        Select(_drive, s.Drive);

        _appsDrive.Items.Add(new LetterItem(null, "next free after photos"));
        foreach (string letter in Letters(s.AppsDrive)) _appsDrive.Items.Add(new LetterItem(letter, LetterNote(letter, used)));
        Select(_appsDrive, s.AppsDrive);
        _appsOn.Checked = s.AppsDriveOn;

        _logDir.Text = _state.LogDir;
        _startup.Checked = _state.StartWithWindows;
        _animate.Checked = s.AnimateIcon;
        _trace.Checked = _state.TraceOn;
        _defender.Checked = _excluded.Count > 0;
    }

    /// <summary>D: to Z:, plus the saved letter if it is one of A: to C: (only settable by hand or with --drive).</summary>
    private static IEnumerable<string> Letters(string? saved)
    {
        if (saved != null && saved[0] < 'D') yield return saved;
        for (char c = 'D'; c <= 'Z'; c++) yield return c + ":";
    }

    /// <summary>"in use" for letters another drive holds, "iPad now" and the like for DiD's own. Never waits on a drive.</summary>
    private string LetterNote(string letter, HashSet<char> used)
    {
        string kind = _state.Kind ?? DeviceKind.Unknown;
        if (letter == _state.MountedDrive) return $"{kind} now";
        if (letter == _state.MountedAppsDrive) return $"{kind} apps now";
        return used.Contains(letter[0]) ? "in use" : "";
    }

    private static void Select(ComboBox box, string? letter)
    {
        for (int i = 0; i < box.Items.Count; i++)
        {
            if (((LetterItem)box.Items[i]!).Letter == letter)
            {
                box.SelectedIndex = i;
                return;
            }
        }
        box.SelectedIndex = 0;
    }

    /// <summary>Where the drives will land with the chosen letters, said under each picker.</summary>
    private void UpdateNotes()
    {
        string preferred = ((LetterItem)_drive.SelectedItem!).Letter!;
        string photos = Landing(preferred, out string? taken);
        _photoPath.Text = $"Photos show up as {photos}\\{PhotoExample}";
        _driveNote.Text = taken == null
            ? ""
            : $"{preferred} is taken by {taken}. The {_state.Kind ?? DeviceKind.Unknown} will go on {photos}, the next free letter, " +
              "and iDryve will say so when it does.";
        _driveNote.Visible = taken != null;

        _appsDrive.Enabled = _appsOn.Checked;
        string? apps = null;
        if (!_appsOn.Checked)
        {
            _appsNote.Text = "Off. Only the photos drive is mounted.";
        }
        else
        {
            string? chosen = ((LetterItem)_appsDrive.SelectedItem!).Letter;
            apps = Landing(chosen ?? Next(photos), out string? appsTaken, exclude: photos);
            _appsNote.Text = chosen != null && appsTaken != null
                ? $"{chosen} is taken by {appsTaken}, so app folders are mapped to {apps}."
                : $"App folders mapped to {apps}.";
        }

        // Defender: the letters the drives land on now, not the preferred ones. A preferred letter another drive
        // holds is that drive's, and excluding it would stop Defender scanning something that is not DiD's.
        _wanted = new List<string>();
        if (_defender.Checked)
        {
            foreach (string? drive in new[] { photos, apps })
                if (DefenderExclusion.For(drive) is string path && !_wanted.Contains(path)) _wanted.Add(path);
        }
        var (remove, add) = DefenderExclusion.Plan(_excluded, _wanted);
        bool change = remove.Count > 0 || add.Count > 0;
        static string Named(IEnumerable<string> paths) => string.Join(" and ", paths);
        _defenderNote.Text =
            !change ? (_excluded.Count > 0 ? $"Defender does not scan {Named(_excluded)}." : "")
            : _wanted.Count > 0
                ? $"Save asks for administrator rights, then Defender stops scanning {Named(_wanted)}." +
                  (_excluded.Count > 0 ? $" Now: {Named(_excluded)}." : "")
                : $"Save asks for administrator rights, then Defender scans {Named(_excluded)} again.";
        _defenderNote.Visible = _defenderNote.Text.Length > 0;
    }

    /// <summary>
    /// Always three lines, blank until copies finish, so the window keeps its size while it is open.
    /// A line holding one space still takes a line's height; an empty one may not.
    /// </summary>
    private void ShowRates()
    {
        IReadOnlyList<string> lines = _rates();
        string text = string.Join("\n", Enumerable.Range(0, CopyRates.Kept).Select(i => i < lines.Count ? lines[i] : " "));
        if (_rateLines.Text != text) _rateLines.Text = text;
    }

    /// <summary>The letter a drive preferring <paramref name="preferred"/> will get, and what holds the preferred one if taken.</summary>
    private string Landing(string preferred, out string? takenBy, string? exclude = null)
    {
        takenBy = null;
        List<string> free = MountSession.FreeDrives(preferred, _ours).Where(d => d != exclude).ToList();
        if (free.Count > 0 && free[0] == preferred) return preferred;
        if (preferred != exclude) takenBy = MountSession.DescribeDrive(preferred);
        else takenBy = "the photos drive";
        return free.Count > 0 ? free[0] : "(no free letter)";
    }

    private static string Next(string drive) => drive.Length == 2 && drive[0] < 'Z' ? (char)(drive[0] + 1) + ":" : "D:";

    private void BrowseLogDir()
    {
        using var dialog = new FolderBrowserDialog
        {
            Description = "Folder for iDryve's logs and read traces",
            UseDescriptionForTitle = true,
            InitialDirectory = Directory.Exists(_logDir.Text) ? _logDir.Text : Log.DefaultDir,
        };
        if (dialog.ShowDialog(this) == DialogResult.OK) _logDir.Text = dialog.SelectedPath;
    }

    private void Save()
    {
        Settings next = _state.Saved.Clone();
        next.Drive = ((LetterItem)_drive.SelectedItem!).Letter!;
        next.AppsDriveOn = _appsOn.Checked;
        next.AppsDrive = ((LetterItem)_appsDrive.SelectedItem!).Letter;
        next.AnimateIcon = _animate.Checked;

        string dir = _logDir.Text.Trim();
        if (dir.Length == 0) dir = Log.DefaultDir;
        bool moveLogs = false;
        bool dirChanged;
        try
        {
            dirChanged = !string.Equals(Path.GetFullPath(dir).TrimEnd('\\'), Path.GetFullPath(_state.LogDir).TrimEnd('\\'),
                StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception)
        {
            dirChanged = true; // CanWrite below says what is wrong with it
        }
        if (dirChanged)
        {
            if (!Log.CanWrite(dir, out string error))
            {
                MessageBox.Show(this, $"iDryve cannot write to {dir}:\n{error}", "iDryve", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                _logDir.Focus();
                return;
            }
            DialogResult answer = MessageBox.Show(this,
                $"Move the existing logs and read traces from\n{_state.LogDir}\nto\n{dir}?\n\n" +
                "Choose No to leave them where they are; new logs go to the new folder either way.",
                "iDryve", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question);
            if (answer == DialogResult.Cancel) return;
            moveLogs = answer == DialogResult.Yes;
        }
        next.LogDir = string.Equals(Path.GetFullPath(dir).TrimEnd('\\'), Log.DefaultDir.TrimEnd('\\'),
            StringComparison.OrdinalIgnoreCase) ? null : Path.GetFullPath(dir);

        if (!ChangeDefender()) return;
        if (_apply(new SettingsChange(next, _startup.Checked, _trace.Checked, moveLogs), this)) Close();
    }

    /// <summary>
    /// Makes Microsoft Defender's exclusions match the box, before the settings are saved, so answering No to either
    /// question leaves everything as it was. False keeps the window open.
    /// </summary>
    private bool ChangeDefender()
    {
        var (remove, add) = DefenderExclusion.Plan(_excluded, _wanted);
        if (remove.Count == 0 && add.Count == 0) return true;
        if (add.Count > 0)
        {
            string drives = string.Join(" and ", _wanted);
            DialogResult answer = MessageBox.Show(this,
                $"Microsoft Defender will stop scanning everything on {drives}.\n\n" +
                "The exclusion is on the drive letters, not on the device. Another drive that takes one of these " +
                "letters while the device is unplugged is not scanned either. If a letter is taken when the device " +
                "is plugged in, iDryve uses another letter, and that one is scanned.\n\n" +
                "Files copied from the drives to this PC are still scanned where they land.\n\n" +
                "Windows asks for administrator rights next. Clearing the box, or uninstalling iDryve, removes the exclusion.",
                "iDryve", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
            if (answer != DialogResult.OK) return false;
        }

        UseWaitCursor = true;
        int code;
        try
        {
            code = DefenderExclusion.Change(_excluded, _wanted);
        }
        finally
        {
            UseWaitCursor = false;
        }
        Log.Info($"Microsoft Defender exclusions: asked for [{string.Join(", ", _wanted)}], had [{string.Join(", ", _excluded)}]; " +
                 (code == 0 ? "done" : $"not done (code {code}): {DefenderExclusion.Explain(code)}"));
        if (code == 0)
        {
            _excluded = new List<string>(_wanted);
            return true;
        }
        MessageBox.Show(this, DefenderExclusion.Explain(code), "iDryve", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        // Shown from the record again: when the administrator prompt was declined nothing changed, and after a
        // failure part of the change may have been made.
        if (_state.DefenderExcluded == null) _excluded = DefenderExclusion.Current();
        UpdateNotes();
        return false;
    }

    private void OpenWebSite(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Log.Info($"Opening {url} failed: {ex.Message}");
        }
    }

    /// <summary>The cat photo embedded in DiD.exe (Assets\cat.jpg), or null if it is missing.</summary>
    private static Image? Cat()
    {
        try
        {
            using Stream? stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("DiD.cat.jpg");
            if (stream == null) return null;
            // Copied out: an Image must keep its stream open, and this one is disposed.
            using var image = Image.FromStream(stream);
            return new Bitmap(image);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static ComboBox DropDown() => new()
    {
        DropDownStyle = ComboBoxStyle.DropDownList, Width = 210, Anchor = AnchorStyles.Left,
    };

    private static Label Wrapping() => new()
    {
        AutoSize = true, MaximumSize = new Size(TextWidth, 0), Margin = new Padding(3, 2, 3, 2),
    };

    private static CheckBox Check(string text) => new() { Text = text, AutoSize = true, Margin = new Padding(3, 3, 3, 3) };

    private sealed record LetterItem(string? Letter, string Note)
    {
        public override string ToString() =>
            Letter == null ? Note : Note.Length == 0 ? Letter : $"{Letter}   {Note}";
    }
}
