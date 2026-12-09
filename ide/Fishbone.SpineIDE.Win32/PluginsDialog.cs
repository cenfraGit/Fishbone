using System.Diagnostics;
using System.Runtime.InteropServices;
using Fishbone;
using NuGet.Versioning;
using SpineIDE.Services;

namespace SpineIDE.Win32;

// insert > manage plugins: installs, updates and removes Fishbone's own plugins in ~/.fishbone/plugins.
// those are for scripts SpineIDE runs itself. a host's script runs with the host's plugins
internal static partial class Program
{
    private const int CommandPlugins = 123;
    // control ids. 1 and 2 are IDOK and IDCANCEL, which the dialog keys send
    private const int PluginsInstallId = 101, PluginsRemoveId = 102, PluginsFolderId = 103, PluginsRefreshId = 104, PluginsCloseId = 105;
    private const uint LVM_DELETEALLITEMS = 0x1009, LVM_GETNEXTITEM = 0x100C, LVM_SETCOLUMNWIDTH = 0x101E, LVM_SETEXTENDEDLISTVIEWSTYLE = 0x1036,
        LVM_INSERTITEMW = 0x104D, LVM_INSERTCOLUMNW = 0x1061, LVM_SETITEMTEXTW = 0x1074;
    private const int LVN_ITEMCHANGED = -101;

    private static readonly HttpClient _pluginHttp = new() { DefaultRequestHeaders = { { "User-Agent", "SpineIDE" } } };
    private static readonly PluginManager _plugins = new(FishbonePluginLoader.DefaultPluginsDirectory, _pluginHttp);
    private static readonly WndProcDelegate _pluginsWndProc = PluginsWndProc;
    private static IntPtr _pluginsWindow, _pluginsNotice, _pluginsList, _pluginsInstall, _pluginsRemove, _pluginsFolder, _pluginsRefresh,
        _pluginsClose, _pluginsStatus;
    private static List<(string Id, InstalledPlugin? Installed, AvailablePlugin? Available)> _pluginRows = [];
    private static IReadOnlyList<AvailablePlugin> _availablePlugins = [];
    private static bool _pluginsBusy, _pluginsClassRegistered;

    // finishes removals and updates that waited on a plugin being loaded, before anything loads one.
    // a folder something still has open waits for the next start
    private static void ApplyPendingPlugins()
    {
        try
        {
            _plugins.ApplyPending();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static void OpenPlugins()
    {
        if (_remoteName is not null)
        {
            MessageBoxW(_window, "This script runs in its host app, with the host's plugins.\n\nThe plugins managed here are for scripts SpineIDE runs itself.",
                "Plugins", 0x40); // MB_ICONINFORMATION
            return;
        }
        if (_pluginsWindow != 0)
        {
            SetForegroundWindow(_pluginsWindow);
            return;
        }

        IntPtr instance = GetModuleHandleW(null);
        if (!_pluginsClassRegistered)
        {
            var windowClass = new WNDCLASSEX
            {
                cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_pluginsWndProc),
                hInstance = instance,
                hIcon = LoadIconW(instance, 32512),
                hCursor = LoadCursorW(IntPtr.Zero, 32512),
                hbrBackground = 16, // COLOR_BTNFACE + 1
                lpszClassName = "SpineIDE.Plugins",
            };
            RegisterClassExW(ref windowClass);
            _pluginsClassRegistered = true;
        }

        // owned by the main window, so it stays in front of it. WS_CAPTION | WS_SYSMENU | WS_THICKFRAME
        GetWindowRect(_window, out RECT owner);
        int width = Scale(680), height = Scale(440);
        _pluginsWindow = CreateWindowExW(0, "SpineIDE.Plugins", "Plugins", 0x00C00000 | 0x00080000 | 0x00040000,
            owner.left + (owner.right - owner.left - width) / 2, owner.top + (owner.bottom - owner.top - height) / 2, width, height,
            _window, IntPtr.Zero, instance, IntPtr.Zero);

        const uint WS_TABSTOP = 0x00010000;
        _pluginsNotice = PluginsChild("STATIC",
            $"Fishbone's own plugins, from nuget.org, for scripts SpineIDE runs itself.\n" +
            "A plugin runs with full access to this computer.", 0);
        // LVS_REPORT | LVS_SINGLESEL | LVS_SHOWSELALWAYS | LVS_NOSORTHEADER
        _pluginsList = PluginsChild("SysListView32", "", WS_TABSTOP | WS_BORDER | 0x1 | 0x4 | 0x8 | 0x8000);
        SetWindowTheme(_pluginsList, "Explorer", null);
        SendMessageW(_pluginsList, LVM_SETEXTENDEDLISTVIEWSTYLE, 0x20 | 0x10000, 0x20 | 0x10000); // LVS_EX_FULLROWSELECT | LVS_EX_DOUBLEBUFFER
        string[] titles = ["Plugin", "Installed", "Latest", "Status"];
        for (int i = 0; i < titles.Length; i++)
        {
            var column = new LVCOLUMNW { mask = 0x2 | 0x4, cx = 100, pszText = titles[i] }; // LVCF_WIDTH | LVCF_TEXT
            SendMessageW(_pluginsList, LVM_INSERTCOLUMNW, i, ref column);
        }
        _pluginsInstall = PluginsChild("BUTTON", "&Install", WS_TABSTOP, PluginsInstallId);
        _pluginsRemove = PluginsChild("BUTTON", "&Remove", WS_TABSTOP, PluginsRemoveId);
        _pluginsFolder = PluginsChild("BUTTON", "&Open folder", WS_TABSTOP, PluginsFolderId);
        _pluginsRefresh = PluginsChild("BUTTON", "Re&fresh", WS_TABSTOP, PluginsRefreshId);
        _pluginsClose = PluginsChild("BUTTON", "Close", WS_TABSTOP, PluginsCloseId);
        _pluginsStatus = PluginsChild("STATIC", "", 0x80); // SS_NOPREFIX, a package name can hold an &
        foreach (IntPtr control in new[] { _pluginsNotice, _pluginsInstall, _pluginsRemove, _pluginsFolder, _pluginsRefresh, _pluginsClose, _pluginsStatus })
            SendMessageW(control, WM_SETFONT, _guiFont, 1);
        SendMessageW(_pluginsList, WM_SETFONT, _treeFont, 1);

        GetClientRect(_pluginsWindow, out RECT client);
        LayoutPlugins(client.right, client.bottom);
        ShowWindow(_pluginsWindow, 1);
        SetFocus(_pluginsList);
        RefreshPlugins();
    }

    private static IntPtr PluginsChild(string className, string text, uint style, int id = 0) =>
        CreateWindowExW(0, className, text, WS_CHILD | WS_VISIBLE | style, 0, 0, 0, 0, _pluginsWindow, id, IntPtr.Zero, IntPtr.Zero);

    private static void LayoutPlugins(int width, int height)
    {
        int margin = Scale(10), notice = Scale(36), button = Scale(96), buttonHeight = Scale(28), status = Scale(20), gap = Scale(8);
        MoveWindow(_pluginsNotice, margin, margin, width - 2 * margin, notice, true);
        int buttonsTop = height - margin - status - gap - buttonHeight;
        MoveWindow(_pluginsList, margin, margin + notice + gap, width - 2 * margin, buttonsTop - gap - margin - notice - gap, true);
        int x = margin;
        foreach (IntPtr control in new[] { _pluginsInstall, _pluginsRemove, _pluginsFolder, _pluginsRefresh })
        {
            MoveWindow(control, x, buttonsTop, button, buttonHeight, true);
            x += button + gap;
        }
        MoveWindow(_pluginsClose, width - margin - button, buttonsTop, button, buttonHeight, true);
        MoveWindow(_pluginsStatus, margin, height - margin - status, width - 2 * margin, status, true);

        // the status column takes what the others leave
        int listWidth = width - 2 * margin - Scale(24);
        int[] widths = [Scale(220), Scale(100), Scale(100)];
        for (int i = 0; i < widths.Length; i++)
            SendMessageW(_pluginsList, LVM_SETCOLUMNWIDTH, i, widths[i]);
        SendMessageW(_pluginsList, LVM_SETCOLUMNWIDTH, 3, Math.Max(Scale(80), listWidth - widths.Sum()));
    }

    private static IntPtr PluginsWndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case WM_SIZE when hwnd == _pluginsWindow && _pluginsStatus != 0:
                LayoutPlugins((int)(lParam & 0xFFFF), (int)((lParam >> 16) & 0xFFFF));
                return 0;
            case WM_COMMAND:
                switch ((int)(wParam & 0xFFFF))
                {
                    case PluginsInstallId: InstallSelectedPlugin(); break;
                    case PluginsRemoveId: RemoveSelectedPlugin(); break;
                    case PluginsFolderId: OpenPluginsFolder(); break;
                    case PluginsRefreshId: RefreshPlugins(); break;
                    case PluginsCloseId or 2: DestroyWindow(hwnd); break; // 2 is IDCANCEL, from Escape
                }
                return 0;
            case WM_NOTIFY when Marshal.PtrToStructure<NMHDR>(lParam) is { code: LVN_ITEMCHANGED } header && header.hwndFrom == _pluginsList:
                UpdatePluginButtons();
                return 0;
            case WM_CLOSE:
                DestroyWindow(hwnd);
                return 0;
            case WM_DESTROY:
                _pluginsWindow = 0;
                _pluginsStatus = 0;
                return 0;
        }
        return DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    // what's in the folder right away, then what nuget.org has once it answers
    private static async void RefreshPlugins()
    {
        ShowPluginRows();
        SetPluginsBusy(true, "checking nuget.org...");
        string done;
        try
        {
            _availablePlugins = await Task.Run(() => _plugins.SearchAsync());
            done = "";
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException or PluginInstallException or System.Text.Json.JsonException)
        {
            done = $"couldn't reach nuget.org: {error.Message}";
        }
        Post(() =>
        {
            if (_pluginsWindow == 0)
                return;
            ShowPluginRows();
            SetPluginsBusy(false, done);
        });
    }

    private static void ShowPluginRows()
    {
        var installed = _plugins.Installed();
        _pluginRows = [.. installed.Select(plugin => plugin.Id)
            .Concat(_availablePlugins.Select(plugin => plugin.Id))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase)
            .Select(id => (id,
                installed.FirstOrDefault(plugin => plugin.Id.Equals(id, StringComparison.OrdinalIgnoreCase)),
                _availablePlugins.FirstOrDefault(plugin => plugin.Id.Equals(id, StringComparison.OrdinalIgnoreCase))))];

        int selected = SelectedPluginRow();
        SendMessageW(_pluginsList, LVM_DELETEALLITEMS, 0, 0);
        for (int i = 0; i < _pluginRows.Count; i++)
        {
            var (id, plugin, available) = _pluginRows[i];
            var item = new LVITEMW { mask = 0x1, iItem = i, pszText = id }; // LVIF_TEXT
            SendMessageW(_pluginsList, LVM_INSERTITEMW, 0, ref item);
            string[] cells = [plugin is null ? "" : plugin.Version ?? "manual", available?.Version ?? "", PluginStatus(plugin, available)];
            for (int column = 0; column < cells.Length; column++)
            {
                var cell = new LVITEMW { iSubItem = column + 1, pszText = cells[column] };
                SendMessageW(_pluginsList, LVM_SETITEMTEXTW, i, ref cell);
            }
        }
        if (selected >= 0 && selected < _pluginRows.Count)
        {
            // LVIS_SELECTED | LVIS_FOCUSED
            var state = new LVITEMW { stateMask = 0x3, state = 0x3 };
            SendMessageW(_pluginsList, 0x102B, selected, ref state); // LVM_SETITEMSTATE
        }
        UpdatePluginButtons();
    }

    private static string PluginStatus(InstalledPlugin? plugin, AvailablePlugin? available)
    {
        if (plugin is null)
            return "";
        if (plugin.RemovalPending)
            return "removed, its files go when SpineIDE restarts";
        if (plugin.UpdatePending is { } pending)
            return $"{pending} is ready, restart SpineIDE to use it";
        if (plugin.Version is null)
            return "copied in by hand";
        return IsNewer(available, plugin) ? "update available" : "installed";
    }

    private static bool IsNewer(AvailablePlugin? available, InstalledPlugin? plugin) =>
        available is not null && plugin?.Version is { } version
        && NuGetVersion.TryParse(available.Version, out NuGetVersion? latest) && NuGetVersion.TryParse(version, out NuGetVersion? current)
        && latest > current;

    private static int SelectedPluginRow() => (int)SendMessageW(_pluginsList, LVM_GETNEXTITEM, -1, 0x2); // LVNI_SELECTED

    private static void UpdatePluginButtons()
    {
        int row = SelectedPluginRow();
        var (id, plugin, available) = row >= 0 && row < _pluginRows.Count ? _pluginRows[row] : default;
        bool canInstall = available is not null && plugin is null;
        bool canUpdate = plugin is { RemovalPending: false, UpdatePending: null } && IsNewer(available, plugin);
        SetWindowTextW(_pluginsInstall, canUpdate ? "&Update" : "&Install");
        EnableWindow(_pluginsInstall, !_pluginsBusy && (canInstall || canUpdate));
        EnableWindow(_pluginsRemove, !_pluginsBusy && plugin is { RemovalPending: false });
        EnableWindow(_pluginsRefresh, !_pluginsBusy);
        if (!_pluginsBusy && available is not null)
            SetWindowTextW(_pluginsStatus, id.Contains("Halcon", StringComparison.OrdinalIgnoreCase)
                ? available.Description + " It needs that version of HALCON installed on this computer."
                : available.Description);
    }

    private static void SetPluginsBusy(bool busy, string status)
    {
        _pluginsBusy = busy;
        UpdatePluginButtons();
        SetWindowTextW(_pluginsStatus, status);
    }

    private static async void InstallSelectedPlugin()
    {
        int row = SelectedPluginRow();
        if (_pluginsBusy || row < 0 || row >= _pluginRows.Count || _pluginRows[row].Available is not { } available)
            return;
        SetPluginsBusy(true, $"installing {available.Id} {available.Version}...");
        IProgress<string> progress = new Progress<string>(text => Post(() => { if (_pluginsWindow != 0) SetWindowTextW(_pluginsStatus, text + "..."); }));
        string done;
        try
        {
            PluginChange change = await Task.Run(() => _plugins.InstallAsync(available.Id, available.Version, progress));
            done = change == PluginChange.Done
                ? $"installed {available.Id} {available.Version}"
                : $"{available.Id} {available.Version} is ready. Restart SpineIDE to use it, the old version is still loaded";
            RefreshPluginDescription();
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException or PluginInstallException or IOException
            or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException)
        {
            done = $"couldn't install {available.Id}: {error.Message}";
        }
        Post(() =>
        {
            if (_pluginsWindow == 0)
                return;
            // a status set after the busy one, or the list's own description would cover it
            SetPluginsBusy(false, "");
            ShowPluginRows();
            SetWindowTextW(_pluginsStatus, done);
        });
    }

    private static async void RemoveSelectedPlugin()
    {
        int row = SelectedPluginRow();
        if (_pluginsBusy || row < 0 || row >= _pluginRows.Count || _pluginRows[row].Installed is not { } plugin)
            return;
        if (MessageBoxW(_pluginsWindow, $"Remove {plugin.Id}? Its folder is deleted.", "Plugins", 0x4 | 0x20) != 6) // MB_YESNO | MB_ICONQUESTION, IDYES
            return;
        SetPluginsBusy(true, $"removing {plugin.Id}...");
        string done;
        try
        {
            PluginChange change = await Task.Run(() => _plugins.Remove(plugin.Folder));
            // either way the loader skips it from now on, so runs and completion no longer have it
            done = change == PluginChange.Done ? $"removed {plugin.Id}" : $"removed {plugin.Id}. Its files are deleted when SpineIDE restarts";
            RefreshPluginDescription();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            done = $"couldn't remove {plugin.Id}: {error.Message}";
        }
        Post(() =>
        {
            if (_pluginsWindow == 0)
                return;
            SetPluginsBusy(false, "");
            ShowPluginRows();
            SetWindowTextW(_pluginsStatus, done);
        });
    }

    // runs read the folder each time already. completion reads it again here, off the ui thread
    private static void RefreshPluginDescription()
    {
        SpineConfiguration.RefreshDescription();
        _ = Task.Run(() =>
        {
            _ = SpineConfiguration.Description;
            Post(() =>
            {
                _analysis = null;
                AnalyzeScript();
            });
        });
    }

    private static void OpenPluginsFolder()
    {
        Directory.CreateDirectory(FishbonePluginLoader.DefaultPluginsDirectory);
        Process.Start(new ProcessStartInfo(FishbonePluginLoader.DefaultPluginsDirectory) { UseShellExecute = true });
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct LVCOLUMNW
    {
        public uint mask;
        public int fmt, cx;
        public string? pszText;
        public int cchTextMax, iSubItem, iImage, iOrder, cxMin, cxDefault, cxIdeal;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct LVITEMW
    {
        public uint mask;
        public int iItem, iSubItem;
        public uint state, stateMask;
        public string? pszText;
        public int cchTextMax, iImage;
        public IntPtr lParam;
        public int iIndent, iGroupId;
        public uint cColumns;
        public IntPtr puColumns, piColFmt;
        public int iGroup;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessageW(IntPtr hwnd, uint msg, IntPtr wParam, ref LVCOLUMNW lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessageW(IntPtr hwnd, uint msg, IntPtr wParam, ref LVITEMW lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool IsDialogMessageW(IntPtr dialog, ref MSG msg);
}
