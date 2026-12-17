using System.ComponentModel;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

// Keep the original namespace so this is a drop-in replacement for the current
// Visual Studio project. The application's DISPLAY name is MyLinks Manager.
namespace MyNewLinksEditor;

/// <summary>
/// Represents one entry in the links JSON array. The JSON field names must
/// remain "name" and "url" for compatibility with existing data files.
/// </summary>
public sealed class LinkItem
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = "";
    [JsonPropertyName("url")]
    public string Url { get; set; } = "";

    // Keep any metadata from the original JSON when editing and saving.
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? OtherFields { get; set; }
}

/// <summary>
/// Main Windows Forms application: opens/edits links, validates their URLs,
/// saves JSON, makes dated backups, restores backups, and exports HTM.
/// </summary>
public sealed class MainForm : Form
{
    // BindingList notifies the grid when items are added or removed.
    // BindingSource connects that in-memory list to the DataGridView.
    private readonly BindingList<LinkItem> links = new();
    private readonly BindingSource source = new();
    private readonly DataGridView grid = new();
    private readonly Label status = new();
    // Active JSON filename; null until the user opens a file.
    private string? currentFile;
    // True when unsaved edits exist; used by the Exit/Open/Revert warning.
    private bool dirty;
    // Tracks a list replacement so future list-change handlers can distinguish
    // reloads from edits. Preserved from the working version.
    private bool loading;
    // Indentation keeps saved files human-readable, and case-insensitive reads
    // accept existing JSON properties with different capitalization.
    private readonly JsonSerializerOptions jsonOptions = new() { WriteIndented = true, PropertyNameCaseInsensitive = true };

    // Persist only the path, not the contents, in the current Windows user's AppData.
    private static readonly string RecentFileSetting = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "MyNewLinksEditor", "last-json-path.txt");

    // Remember the last successfully exported HTM file separately from the JSON
    // file setting. This stores an absolute path across application restarts.
    // Keeping these two preferences separate preserves the existing JSON behavior.
    private static readonly string RecentHtmSetting = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "MyNewLinksEditor", "last-htm-path.txt");

    // Retrieve the previous HTM destination even if the file was subsequently
    // deleted. We can still suggest its filename and, if available, its folder.
    private static string? ReadRecentHtmPath()
    {
        try
        {
            if (!File.Exists(RecentHtmSetting)) return null;
            string path = File.ReadAllText(RecentHtmSetting).Trim();
            return Path.IsPathFullyQualified(path) &&
                   string.Equals(Path.GetExtension(path), ".htm", StringComparison.OrdinalIgnoreCase)
                ? path : null;
        }
        catch { return null; } // First run or inaccessible setting: use default.
    }

    // Called ONLY after an HTM export has been written successfully. If saving
    // this preference fails, the export itself is still usable.
    private static void RememberHtmPath(string path)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(RecentHtmSetting)!);
            File.WriteAllText(RecentHtmSetting, path);
        }
        catch { /* Nonfatal: the next export will use the default destination. */ }
    }

    // Read the last-used JSON path. Missing files or inaccessible settings are
    // harmless: the user can still choose a file manually with Open JSON.
    private static string? ReadRecentFile()
    {
        try
        {
            if (!File.Exists(RecentFileSetting)) return null;
            string path = File.ReadAllText(RecentFileSetting).Trim();
            return File.Exists(path) ? path : null;
        }
        catch { return null; }
    }

    // Store the path for the next run. Never copy link contents into settings.
    private static void RememberFile(string path)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(RecentFileSetting)!);
            File.WriteAllText(RecentFileSetting, path);
        }
        catch { /* Nonfatal: Open JSON will still work without the preference. */ }
    }

    // Construct the user interface, register events, and reopen the last file
    // after the form is first shown. Controls are created in code, not Designer.
    public MainForm()
    {
        Text = "MyLinks Manager";
        Width = 1050;
        Height = 680;
        MinimumSize = new Size(660, 420);
        StartPosition = FormStartPosition.CenterScreen;

        // This label appears ABOVE the toolbar. It changes only the visible form,
        // not the JSON schema, backup filenames, or the location of saved settings.
        var copyright = new Label
        {
            Text = "Copyright (C) 2026/2027 - Tatertodd (R) - All Rights Reserved - imtatertodd@gmail.com",
            Dock = DockStyle.Top,
            Height = 37,
            TextAlign = ContentAlignment.MiddleCenter,
            Padding = new Padding(8, 3, 8, 3),
            AutoEllipsis = true
        };

        var toolbar = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, WrapContents = true, Padding = new Padding(10, 10, 10, 4) };
        // All toolbar commands share the same size, layout, and error wrapper.
        void Button(string text, Action action)
        {
            var b = new Button { Text = text, AutoSize = true, MinimumSize = new Size(90, 34), Margin = new Padding(3) };
            b.Click += (_, _) => Safe(action);
            toolbar.Controls.Add(b);
        }
        Button("Open JSON", OpenJson);
        Button("Add", AddLink);
        Button("Edit", EditLink);
        Button("Delete", DeleteLink);
        Button("Invalid Links", ReviewInvalidLinks);
        Button("Save", SaveJson);
        Button("Backup", Backup);
        Button("Revert", Revert);
        Button("Export HTM", ExportHtml);
        Button("Exit", Close);

        // Display the two editable-by-dialog fields as read-only grid columns.
        source.DataSource = links;
        grid.Dock = DockStyle.Fill;
        grid.DataSource = source;
        grid.AutoGenerateColumns = false;
        grid.AllowUserToAddRows = false;
        grid.AllowUserToDeleteRows = false;
        grid.ReadOnly = true;
        grid.MultiSelect = false;
        grid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
        grid.RowHeadersVisible = false;
        grid.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill;
        grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "Name", DataPropertyName = nameof(LinkItem.Name), FillWeight = 40 });
        grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "URL", DataPropertyName = nameof(LinkItem.Url), FillWeight = 60 });
        grid.CellDoubleClick += (_, e) => { if (e.RowIndex >= 0) Safe(EditLink); };
        // Flag locally invalid URLs with a pink background. This does not
        // make a network request to test whether a page actually exists.
        grid.RowPrePaint += (_, e) =>
        {
            if (e.RowIndex >= 0 && e.RowIndex < links.Count)
            {
                bool invalid = !Valid(links[e.RowIndex]);
                grid.Rows[e.RowIndex].DefaultCellStyle.BackColor = invalid ? Color.MistyRose : Color.White;
                grid.Rows[e.RowIndex].DefaultCellStyle.ForeColor = Color.Black;
            }
        };
        status.Dock = DockStyle.Bottom;
        status.AutoSize = false;
        status.Height = 35;
        status.Padding = new Padding(10, 8, 3, 3);
        status.Text = "Open MyNewLinks.json to begin.";
        Controls.Add(grid);
        Controls.Add(toolbar);
        // Docked at the top before the toolbar in the final visual layout.
        Controls.Add(copyright);
        Controls.Add(status);
        // Give the user a chance to keep the window open if edits are unsaved.
        FormClosing += (_, e) => { if (!ConfirmDiscard()) e.Cancel = true; };
        // Restore the last-opened JSON file automatically across app sessions.
        Shown += (_, _) =>
        {
            string? last = ReadRecentFile();
            if (last is null) return;
            try
            {
                var items = ReadLinks(last);
                currentFile = last;
                ReplaceList(items);
                SetStatus($"Reopened {Path.GetFileName(last)} ({links.Count} links). Last folder remembered.");
            }
            catch (Exception ex)
            {
                SetStatus("Last file could not be reopened. Use Open JSON to select it again.");
                MessageBox.Show(this, "Could not reopen the last JSON file: " + ex.Message,
                    "MyLinks Manager", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        };
    }

    // Unhandled command exceptions are shown to the user instead of crashing
    // the entire editor. Individual operations preserve their existing logic.
    private void Safe(Action action)
    {
        try { action(); }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "MyLinks Manager Error", MessageBoxButtons.OK, MessageBoxIcon.Error); }
    }

    // Refresh both the title bar and bottom status line. An asterisk indicates
    // unsaved changes, and the current filename helps identify the open data.
    private void SetStatus(string message)
    {
        Text = "MyLinks Manager" + (currentFile is null ? "" : " - " + Path.GetFileName(currentFile)) + (dirty ? " *" : "");
        status.Text = message;
    }

    // Return true if no changes exist or the user accepts losing them.
    private bool ConfirmDiscard() => !dirty || MessageBox.Show(this,
        "You have unsaved changes. Discard those changes?", "Unsaved Changes",
        MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == DialogResult.Yes;

    // Syntactic validation: require a name and an absolute http/https/edge URL.
    // This does NOT verify the link is reachable or safe on the internet.
    private static bool Valid(LinkItem link) => !string.IsNullOrWhiteSpace(link.Name)
        && Uri.TryCreate(link.Url.Trim(), UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps ||
            uri.Scheme.Equals("edge", StringComparison.OrdinalIgnoreCase));

    // Replace grid data as a unit when opening or restoring a saved file.
    // Reset the change flag because the list now matches disk.
    private void ReplaceList(IEnumerable<LinkItem> items)
    {
        loading = true;
        try
        {
            links.Clear();
            foreach (var item in items) links.Add(item);
        }
        finally { loading = false; }
        dirty = false;
        int invalid = links.Count(x => !Valid(x));
        SetStatus($"{links.Count} links loaded. {invalid} need attention (highlighted pink). Double-click to edit.");
    }

    // Deserialize an array of links while tolerating empty/null entries so
    // broken records can be repaired through the editor.
    private List<LinkItem> ReadLinks(string path)
    {
        var data = JsonSerializer.Deserialize<List<LinkItem>>(File.ReadAllText(path, Encoding.UTF8), jsonOptions)
            ?? throw new InvalidDataException("The JSON must contain an array of links.");
        // The editor must open imperfect records so they can be repaired.
        // Convert JSON null records to editable empty entries rather than crashing.
        return data.Select(x => x ?? new LinkItem()).ToList();
    }

    // Prompt for a JSON file, discard any old edits only with consent, then
    // remember the chosen path for the next application launch.
    private void OpenJson()
    {
        if (!ConfirmDiscard()) return;
        using var dialog = new OpenFileDialog
        {
            Filter = "JSON files (*.json)|*.json|All files (*.*)|*.*",
            Title = "Open MyNewLinks.json",
            FileName = Path.GetFileName(currentFile ?? ReadRecentFile() ?? "MyNewLinks.json"),
            InitialDirectory = Path.GetDirectoryName(currentFile ?? ReadRecentFile() ?? "")
                ?? Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)
        };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        var items = ReadLinks(dialog.FileName);
        currentFile = dialog.FileName;
        ReplaceList(items);
        RememberFile(currentFile);
    }

    // Safely obtain the currently highlighted link, or null if none is chosen.
    private LinkItem? Selected() => grid.CurrentRow?.DataBoundItem as LinkItem;

    // Dialog buttons live in a separate bottom panel, with generous clearance for Windows scaling.
    // Shared footer keeps actions away from dialog edges and Windows scaling.
    private static FlowLayoutPanel DialogButtons()
    {
        return new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom,
            Height = 76,
            Padding = new Padding(12, 12, 16, 12),
            FlowDirection = FlowDirection.RightToLeft,
            WrapContents = false
        };
    }

    // Reusable Add/Edit dialog. An existing item fills the fields initially;
    // OK checks syntax, Cancel leaves the original record unchanged.
    private LinkItem? LinkDialog(LinkItem? item)
    {
        using var dialog = new Form
        {
            Text = item is null ? "Add Link" : "Edit Link",
            ClientSize = new Size(760, 240),
            MinimumSize = new Size(530, 300),
            StartPosition = FormStartPosition.CenterParent,
            AutoScaleMode = AutoScaleMode.Font
        };
        var fields = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(16, 22, 16, 8), ColumnCount = 2, RowCount = 2 };
        fields.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 70));
        fields.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        fields.RowStyles.Add(new RowStyle(SizeType.Absolute, 54));
        fields.RowStyles.Add(new RowStyle(SizeType.Absolute, 54));
        var name = new TextBox { Dock = DockStyle.Fill, Text = item?.Name ?? "" };
        var url = new TextBox { Dock = DockStyle.Fill, Text = item?.Url ?? "https://" };
        fields.Controls.Add(new Label { Text = "Name", AutoSize = true, Anchor = AnchorStyles.Left }, 0, 0);
        fields.Controls.Add(name, 1, 0);
        fields.Controls.Add(new Label { Text = "URL", AutoSize = true, Anchor = AnchorStyles.Left }, 0, 1);
        fields.Controls.Add(url, 1, 1);
        var buttons = DialogButtons();
        var ok = new Button { Text = "OK", Width = 100, Height = 38 };
        var cancel = new Button { Text = "Cancel", Width = 100, Height = 38, DialogResult = DialogResult.Cancel };
        ok.Click += (_, _) =>
        {
            if (!Valid(new LinkItem { Name = name.Text.Trim(), Url = url.Text.Trim() }))
            {
                MessageBox.Show(dialog, "Enter a name and a complete http://, https://, or edge:// URL.", "Check Link");
                return;
            }
            dialog.DialogResult = DialogResult.OK;
        };
        buttons.Controls.Add(ok);
        buttons.Controls.Add(cancel);
        dialog.Controls.Add(fields);
        dialog.Controls.Add(buttons);
        dialog.AcceptButton = ok;
        dialog.CancelButton = cancel;
        return dialog.ShowDialog(this) == DialogResult.OK
            ? new LinkItem { Name = name.Text.Trim(), Url = url.Text.Trim() }
            : null;
    }

    // Explain why a particular record was flagged as invalid.
    private static string InvalidReason(LinkItem x)
    {
        if (string.IsNullOrWhiteSpace(x.Name)) return "Missing name";
        if (string.IsNullOrWhiteSpace(x.Url)) return "Missing URL";
        return "URL is not HTTP, HTTPS, or Edge";
    }

    // Show every invalid link, including its original record number and reason.
    // Edit or Delete updates the same list used by Save and HTM export.
    // Display invalid entries and allow correction or deletion without losing
    // the original overall list or silently writing changes to disk.
    private void ReviewInvalidLinks()
    {
        if (currentFile is null) { MessageBox.Show(this, "Open a JSON file first."); return; }
        using var dialog = new Form
        {
            Text = "Review Invalid Links",
            ClientSize = new Size(850, 460),
            MinimumSize = new Size(600, 360),
            StartPosition = FormStartPosition.CenterParent,
            AutoScaleMode = AutoScaleMode.Font
        };
        var notice = new Label
        {
            Dock = DockStyle.Top,
            Height = 45,
            Padding = new Padding(12),
            Text = "Select a problem record, then Edit or Delete it. Changes are not written until Save."
        };
        var list = new ListBox { Dock = DockStyle.Fill, HorizontalScrollbar = true, Font = new Font("Consolas", 10) };
        List<LinkItem> problems = new();
        // Rebuild the invalid-only list after every edit/delete, keeping
        // reported record numbers in sync with the main list.
        void RefreshProblems()
        {
            problems = links.Where(x => !Valid(x)).ToList();
            list.Items.Clear();
            foreach (var x in problems)
                list.Items.Add($"Record {links.IndexOf(x) + 1}: {InvalidReason(x)} | {x.Name} | {x.Url}");
            if (list.Items.Count > 0) list.SelectedIndex = 0;
            notice.Text = problems.Count == 0
                ? "No invalid links remain. Click Close, then Save."
                : $"{problems.Count} link(s) need attention. Select one and Edit or Delete it.";
            grid.Invalidate();
        }
        var buttons = DialogButtons();
        var close = new Button { Text = "Close", Width = 105, Height = 38, DialogResult = DialogResult.OK };
        var delete = new Button { Text = "Delete", Width = 105, Height = 38 };
        var edit = new Button { Text = "Edit", Width = 105, Height = 38 };
        edit.Click += (_, _) => Safe(() =>
        {
            if (list.SelectedIndex < 0) return;
            var original = problems[list.SelectedIndex];
            var changed = LinkDialog(original);
            if (changed is null) return;
            original.Name = changed.Name;
            original.Url = changed.Url;
            source.ResetBindings(false);
            dirty = true;
            RefreshProblems();
            SetStatus("Invalid link corrected. Click Save to keep the change.");
        });
        delete.Click += (_, _) => Safe(() =>
        {
            if (list.SelectedIndex < 0) return;
            var original = problems[list.SelectedIndex];
            if (MessageBox.Show(dialog, $"Delete record {links.IndexOf(original) + 1}: '{original.Name}'?",
                "Confirm Delete", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
            links.Remove(original);
            dirty = true;
            RefreshProblems();
            SetStatus("Invalid link deleted. Click Save to keep the change.");
        });
        buttons.Controls.Add(close);
        buttons.Controls.Add(delete);
        buttons.Controls.Add(edit);
        dialog.Controls.Add(list);
        dialog.Controls.Add(notice);
        dialog.Controls.Add(buttons);
        dialog.AcceptButton = edit;
        dialog.CancelButton = close;
        RefreshProblems();
        dialog.ShowDialog(this);
    }

    // Add a validated record to memory. It is not permanent until Save.
    private void AddLink()
    {
        if (currentFile is null) { MessageBox.Show(this, "Open a JSON file first."); return; }
        var added = LinkDialog(null);
        if (added is null) return;
        links.Add(added);
        dirty = true;
        SetStatus("New link added. Click Save to keep it.");
    }

    // Edit the selected record. ResetBindings refreshes grid display because
    // LinkItem is not an INotifyPropertyChanged object.
    private void EditLink()
    {
        if (Selected() is not { } current) return;
        var edited = LinkDialog(current);
        if (edited is null) return;
        current.Name = edited.Name;
        current.Url = edited.Url;
        source.ResetBindings(false);
        dirty = true;
        SetStatus("Link edited. Click Save to keep it.");
    }

    // Require confirmation before removing the highlighted record in memory.
    private void DeleteLink()
    {
        if (Selected() is not { } current) return;
        if (MessageBox.Show(this, $"Delete '{current.Name}'?", "Confirm Delete",
            MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
        links.Remove(current);
        dirty = true;
        SetStatus("Link deleted. Click Save to keep the change.");
    }

    // Throw a friendly error instead of attempting file actions without a path.
    private string RequireFile() => currentFile ?? throw new InvalidOperationException("Open a JSON file first.");

    // A backup is a snapshot of the current saved JSON. Collisions within the same minute get -2, -3, etc.
    // Duplicate a saved JSON into the same folder using date/time stamps.
    // A numeric suffix prevents accidental overwrite within one minute.
    private string Snapshot(string path)
    {
        string folder = Path.GetDirectoryName(path)!;
        string stamp = DateTime.Now.ToString("MMddyy-HHmm", CultureInfo.InvariantCulture);
        string basename = "MyNewLinks-" + stamp;
        string candidate = Path.Combine(folder, basename + ".json");
        for (int i = 2; File.Exists(candidate); i++) candidate = Path.Combine(folder, basename + "-" + i + ".json");
        File.Copy(path, candidate, overwrite: false);
        return candidate;
    }

    // Warn about invalid links; snapshot the old file; write fresh JSON to a
    // temporary file; replace the original; snapshot the new saved version.
    // This intentionally preserves the working backup behavior.
    private void SaveJson()
    {
        string path = RequireFile();
        int invalid = links.Count(x => !Valid(x));
        if (invalid > 0 && MessageBox.Show(this,
            $"{invalid} link(s) still have a missing name or invalid HTTP/HTTPS/Edge URL. Save them anyway?\nYou can fix them later; HTM export will omit these entries.",
            "Unresolved Links", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
        // Preserve the prior version before replacing it, then also snapshot the new saved file.
        string prior = Snapshot(path);
        string temp = Path.Combine(Path.GetDirectoryName(path)!, ".MyNewLinks-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(links.ToList(), jsonOptions), new UTF8Encoding(false));
            File.Move(temp, path, overwrite: true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
        string latest = Snapshot(path);
        dirty = false;
        SetStatus("Saved. Before-save backup: " + Path.GetFileName(prior) + " | New backup: " + Path.GetFileName(latest));
    }

    // Manual backup copies the currently SAVED file; outstanding edits are
    // specifically not included until the user clicks Save.
    private void Backup()
    {
        string name = Snapshot(RequireFile());
        SetStatus("Backup created: " + Path.GetFileName(name) + (dirty ? " (unsaved edits are NOT in this backup)" : ""));
    }

    // Discover backups named MyNewLinks-MMddyy-HHmm[-N].json, newest first.
    // Read/check the selected archive and create a safety copy of the current
    // file before restoring. Never change the backup naming scheme casually.
    private void Revert()
    {
        string path = RequireFile();
        if (!ConfirmDiscard()) return;
        string folder = Path.GetDirectoryName(path)!;
        var options = Directory.GetFiles(folder, "MyNewLinks-*.json")
            .Select(f => (Path: f, Match: Regex.Match(Path.GetFileName(f), @"^MyNewLinks-(\d{6})-(\d{4})(?:-(\d+))?\.json$", RegexOptions.IgnoreCase)))
            .Where(x => x.Match.Success)
            .Select(x =>
            {
                string date = x.Match.Groups[1].Value;
                string time = x.Match.Groups[2].Value;
                bool parsed = DateTime.TryParseExact(date + time, "MMddyyHHmm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var when);
                return (x.Path, When: when, ValidDate: parsed, Suffix: x.Match.Groups[3].Value);
            })
            .Where(x => x.ValidDate)
            .OrderByDescending(x => x.When).ThenByDescending(x => x.Suffix.Length == 0 ? 1 : int.TryParse(x.Suffix, out var n) ? n : 1).ToList();
        if (options.Count == 0) { MessageBox.Show(this, "No dated backups were found in this folder."); return; }
        using var dialog = new Form
        {
            Text = "Select Backup to Revert",
            ClientSize = new Size(680, 465),
            MinimumSize = new Size(570, 350),
            StartPosition = FormStartPosition.CenterParent,
            AutoScaleMode = AutoScaleMode.Font
        };
        var list = new ListBox { Dock = DockStyle.Fill, HorizontalScrollbar = true };
        foreach (var x in options)
            list.Items.Add(x.When.ToString("MMM d, yyyy  h:mm tt") + "   |   " + Path.GetFileName(x.Path));
        list.SelectedIndex = 0;
        var controls = DialogButtons();
        var restore = new Button { Text = "Revert", Width = 105, Height = 38, DialogResult = DialogResult.OK };
        var cancel = new Button { Text = "Cancel", Width = 105, Height = 38, DialogResult = DialogResult.Cancel };
        controls.Controls.Add(restore);
        controls.Controls.Add(cancel);
        dialog.Controls.Add(list);
        dialog.Controls.Add(controls);
        dialog.AcceptButton = restore;
        dialog.CancelButton = cancel;
        if (dialog.ShowDialog(this) != DialogResult.OK || list.SelectedIndex < 0) return;
        string selectedPath = options[list.SelectedIndex].Path;
        var restored = ReadLinks(selectedPath); // Validate desired backup before touching the active file.
        if (MessageBox.Show(this, "Replace the active JSON with this backup? A safety backup of the current file will be made first.",
            "Confirm Revert", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
        string safety = Snapshot(path);
        File.Copy(selectedPath, path, overwrite: true);
        ReplaceList(restored);
        SetStatus("Reverted from " + Path.GetFileName(selectedPath) + ". Safety backup: " + Path.GetFileName(safety));
    }

    // Export valid links as alphabetically ordered, HTML-encoded HTM anchors.
    // Invalid entries are omitted if the user chooses to proceed; unsaved
    // edits require consent before they are included in generated HTM.
    private void ExportHtml()
    {
        RequireFile();
        int invalid = links.Count(x => !Valid(x));
        if (invalid > 0)
        {
            var choice = MessageBox.Show(this,
                $"{invalid} invalid links found.\nYes: export valid links only.\nNo: review/correct invalid links now.\nCancel: stop export.",
                "Export HTM Options", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Information);
            if (choice == DialogResult.Cancel) return;
            if (choice == DialogResult.No)
            {
                ReviewInvalidLinks();
                // Caller can choose Export again after reviewing.
                return;
            }
        }
        if (dirty && MessageBox.Show(this, "HTM will include unsaved changes. Continue?", "Export HTM",
            MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
        // Offer the absolute filename and folder from the last completed export.
        // On first use, suggest TaterToddsLinks.htm next to the opened JSON.
        // If its original folder no longer exists, fall back to the JSON folder.
        string? lastHtmPath = ReadRecentHtmPath();
        string defaultFolder = Path.GetDirectoryName(currentFile)!;
        string suggestedFolder = lastHtmPath is null ? defaultFolder : Path.GetDirectoryName(lastHtmPath)!;
        if (!Directory.Exists(suggestedFolder)) suggestedFolder = defaultFolder;
        string suggestedName = lastHtmPath is null
            ? "TaterToddsLinks.htm" : Path.GetFileName(lastHtmPath);

        using var dialog = new SaveFileDialog
        {
            Title = "Export TaterTodd's Links as HTM",
            Filter = "HTM files (*.htm)|*.htm",
            DefaultExt = "htm",
            AddExtension = true,
            FileName = suggestedName,
            InitialDirectory = suggestedFolder,
            OverwritePrompt = true
        };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;

        // The export format requested is .htm, even when the user types another
        // extension. Do not silently overwrite a differently named existing file.
        string outputPath = Path.ChangeExtension(dialog.FileName, ".htm");
        if (!string.Equals(outputPath, dialog.FileName, StringComparison.OrdinalIgnoreCase) &&
            File.Exists(outputPath) &&
            MessageBox.Show(this, $"'{outputPath}' already exists. Replace it?",
                "Confirm HTM Overwrite", MessageBoxButtons.YesNo,
                MessageBoxIcon.Warning) != DialogResult.Yes) return;
        var sb = new StringBuilder();
        sb.AppendLine("<!DOCTYPE html>");
        sb.AppendLine("<html lang=\"en\"><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width,initial-scale=1\">");
        sb.AppendLine("<title>Tatertodd’s Links</title>");
        sb.AppendLine("<style>body{font-family:Arial,Helvetica,sans-serif;background:#f4f4f4;padding:20px;color:#222}h1{color:#2c3e50}li{margin:10px 0;overflow-wrap:anywhere}a{color:#155a9c}a:hover{text-decoration:none}</style></head><body>");
        sb.AppendLine("<h1>TaterTodd’s Links</h1><br><hr><br><ul>");
        foreach (var link in links.Where(Valid).OrderBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase))
            sb.AppendLine("<li><a href=\"" + WebUtility.HtmlEncode(link.Url) + "\" target=\"_blank\" rel=\"noopener noreferrer\">" + WebUtility.HtmlEncode(link.Name) + "</a></li>");
        sb.AppendLine("</ul></body></html>");
        // Persist the destination only after writing succeeds. The next run's
        // Export HTM dialog will preselect the exact same file and folder.
        File.WriteAllText(outputPath, sb.ToString(), new UTF8Encoding(false));
        RememberHtmPath(outputPath);
        SetStatus("HTM exported: " + outputPath);
    }
}
