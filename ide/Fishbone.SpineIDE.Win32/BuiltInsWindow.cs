using System.Runtime.InteropServices;
using Fishbone;
using Fishbone.DebugClient;
using SpineIDE.Services;

namespace SpineIDE.Win32;

// insert > browse built-ins: every name a script has in scope, with the arguments it takes.
// while a host's script is shown they're the host's, otherwise SpineIDE's own and its plugins'
internal static partial class Program
{
    private const int CommandBuiltIns = 124;
    private const int BuiltInsSearchId = 101, BuiltInsListId = 102;
    private const int EN_CHANGE = 0x300;
    private const uint SCI_GETREADONLY = 2140, WM_SETREDRAW = 0x000B;

    private static readonly WndProcDelegate _builtInsWndProc = BuiltInsWndProc;
    private static IntPtr _builtInsWindow, _builtInsSearch, _builtInsList, _builtInsStatus;
    private static bool _builtInsClassRegistered;
    private static List<(string Name, string Kind, string Signature)> _builtInRows = [], _shownBuiltInRows = [];
    // the host's names, asked for once per attach, on its first pause
    private static IReadOnlyList<FishboneDebugBuiltIn>? _remoteBuiltIns;

    private static async void LoadRemoteBuiltIns(IFishboneDebugClientSession session)
    {
        try
        {
            var builtIns = await session.GetBuiltInsAsync();
            Post(() => _remoteBuiltIns = builtIns);
        }
        catch (Exception)
        {
            // an older host that doesn't serve the request, or one that went away. the window says so
        }
    }

    private static void OpenBuiltIns()
    {
        if (_builtInsWindow != 0)
        {
            LoadBuiltInRows();
            SetForegroundWindow(_builtInsWindow);
            SetFocus(_builtInsSearch);
            return;
        }

        IntPtr instance = GetModuleHandleW(null);
        if (!_builtInsClassRegistered)
        {
            var windowClass = new WNDCLASSEX
            {
                cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_builtInsWndProc),
                hInstance = instance,
                hIcon = LoadIconW(instance, 32512),
                hCursor = LoadCursorW(IntPtr.Zero, 32512),
                hbrBackground = 16, // COLOR_BTNFACE + 1
                lpszClassName = "SpineIDE.BuiltIns",
            };
            RegisterClassExW(ref windowClass);
            _builtInsClassRegistered = true;
        }

        // WS_CAPTION | WS_SYSMENU | WS_THICKFRAME, owned by the main window so it stays in front of it
        GetWindowRect(_window, out RECT owner);
        int width = Scale(720), height = Scale(520);
        _builtInsWindow = CreateWindowExW(0, "SpineIDE.BuiltIns", "Built-ins", 0x00C00000 | 0x00080000 | 0x00040000,
            owner.left + (owner.right - owner.left - width) / 2, owner.top + (owner.bottom - owner.top - height) / 2, width, height,
            _window, IntPtr.Zero, instance, IntPtr.Zero);

        const uint WS_TABSTOP = 0x00010000;
        _builtInsSearch = CreateWindowExW(0x200, "EDIT", "", WS_CHILD | WS_VISIBLE | WS_TABSTOP | ES_AUTOHSCROLL, 0, 0, 0, 0,
            _builtInsWindow, BuiltInsSearchId, IntPtr.Zero, IntPtr.Zero); // WS_EX_CLIENTEDGE
        SendMessageW(_builtInsSearch, 0x1501, 1, "search"); // EM_SETCUEBANNER, shown while empty
        // LVS_REPORT | LVS_SINGLESEL | LVS_SHOWSELALWAYS | LVS_NOSORTHEADER
        _builtInsList = CreateWindowExW(0, "SysListView32", "", WS_CHILD | WS_VISIBLE | WS_TABSTOP | WS_BORDER | 0x1 | 0x4 | 0x8 | 0x8000,
            0, 0, 0, 0, _builtInsWindow, BuiltInsListId, IntPtr.Zero, IntPtr.Zero);
        SetWindowTheme(_builtInsList, "Explorer", null);
        SendMessageW(_builtInsList, LVM_SETEXTENDEDLISTVIEWSTYLE, 0x20 | 0x10000, 0x20 | 0x10000); // LVS_EX_FULLROWSELECT | LVS_EX_DOUBLEBUFFER
        string[] titles = ["Name", "Arguments", "Kind"];
        for (int i = 0; i < titles.Length; i++)
        {
            var column = new LVCOLUMNW { mask = 0x2 | 0x4, cx = 100, pszText = titles[i] }; // LVCF_WIDTH | LVCF_TEXT
            SendMessageW(_builtInsList, LVM_INSERTCOLUMNW, i, ref column);
        }
        _builtInsStatus = CreateWindowExW(0, "STATIC", "", WS_CHILD | WS_VISIBLE | 0x80, 0, 0, 0, 0, _builtInsWindow, 0, IntPtr.Zero, IntPtr.Zero); // SS_NOPREFIX
        SendMessageW(_builtInsSearch, WM_SETFONT, _guiFont, 1);
        SendMessageW(_builtInsStatus, WM_SETFONT, _guiFont, 1);
        SendMessageW(_builtInsList, WM_SETFONT, _treeFont, 1);

        GetClientRect(_builtInsWindow, out RECT client);
        LayoutBuiltIns(client.right, client.bottom);
        LoadBuiltInRows();
        ShowWindow(_builtInsWindow, 1);
        SetFocus(_builtInsSearch);
    }

    private static void LayoutBuiltIns(int width, int height)
    {
        int margin = Scale(10), search = Scale(26), status = Scale(20), gap = Scale(8);
        MoveWindow(_builtInsSearch, margin, margin, width - 2 * margin, search, true);
        MoveWindow(_builtInsList, margin, margin + search + gap, width - 2 * margin, height - 2 * margin - search - status - 2 * gap, true);
        MoveWindow(_builtInsStatus, margin, height - margin - status, width - 2 * margin, status, true);

        // the arguments column takes what the others leave
        int name = Scale(200), kind = Scale(80);
        SendMessageW(_builtInsList, LVM_SETCOLUMNWIDTH, 0, name);
        SendMessageW(_builtInsList, LVM_SETCOLUMNWIDTH, 1, Math.Max(Scale(120), width - 2 * margin - Scale(24) - name - kind));
        SendMessageW(_builtInsList, LVM_SETCOLUMNWIDTH, 2, kind);
    }

    private static IntPtr BuiltInsWndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case WM_SIZE when _builtInsStatus != 0:
                LayoutBuiltIns((int)(lParam & 0xFFFF), (int)((lParam >> 16) & 0xFFFF));
                return 0;
            case WM_COMMAND:
                switch ((int)(wParam & 0xFFFF))
                {
                    case BuiltInsSearchId when (int)(wParam >> 16) == EN_CHANGE: ShowBuiltInRows(); break;
                    case 1: InsertSelectedBuiltIn(); break; // IDOK, from enter
                    case 2: DestroyWindow(hwnd); break; // IDCANCEL, from escape
                }
                return 0;
            case WM_NOTIFY when Marshal.PtrToStructure<NMHDR>(lParam) is { code: NM_DBLCLK } header && header.hwndFrom == _builtInsList:
                InsertSelectedBuiltIn();
                return 0;
            case WM_CLOSE:
                DestroyWindow(hwnd);
                return 0;
            case WM_DESTROY:
                _builtInsWindow = 0;
                _builtInsStatus = 0;
                return 0;
        }
        return DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    // one row per overload, so each shows the arguments it takes
    private static void LoadBuiltInRows()
    {
        IEnumerable<FishboneDebugBuiltIn> builtIns = _remoteName is not null
            ? _remoteBuiltIns ?? []
            : SpineConfiguration.Description is { } description
                ? description.Symbols
                    .Where(symbol => symbol.Kind != FishboneSymbolKind.Namespace)
                    .OrderBy(symbol => symbol.Name, StringComparer.OrdinalIgnoreCase)
                    .Select(symbol => new FishboneDebugBuiltIn(symbol.Name, symbol.Kind.ToString().ToLowerInvariant(),
                        symbol.Kind is FishboneSymbolKind.Value or FishboneSymbolKind.Constant ? ReservedTypes.FriendlyName(symbol.Type) : "",
                        [.. symbol.Signatures.Select(signature => signature.ToString())]))
                : [];
        _builtInRows = [.. builtIns.SelectMany(builtIn => builtIn.Signatures.Count == 0
            ? [(builtIn.Name, builtIn.Kind, builtIn.Type)]
            : builtIn.Signatures.Select(signature => (Name: builtIn.Name, Kind: builtIn.Kind, Signature: signature)))];
        ShowBuiltInRows();
    }

    private static void ShowBuiltInRows()
    {
        var text = new System.Text.StringBuilder(256);
        GetWindowTextW(_builtInsSearch, text, text.Capacity);
        string search = text.ToString().Trim();
        // exact matches first, then names (or the last part of a dotted name) that start with it, then the rest.
        // OrderBy is stable, so each group stays alphabetical
        _shownBuiltInRows = [.. _builtInRows
            .Where(row => row.Name.Contains(search, StringComparison.OrdinalIgnoreCase))
            .OrderBy(row => row.Name.Equals(search, StringComparison.OrdinalIgnoreCase) ? 0
                : row.Name.StartsWith(search, StringComparison.OrdinalIgnoreCase)
                    || row.Name[(row.Name.LastIndexOf('.') + 1)..].StartsWith(search, StringComparison.OrdinalIgnoreCase) ? 1
                : 2)];
        SendMessageW(_builtInsList, WM_SETREDRAW, 0, 0);
        SendMessageW(_builtInsList, LVM_DELETEALLITEMS, 0, 0);
        for (int i = 0; i < _shownBuiltInRows.Count; i++)
        {
            var (name, kind, signature) = _shownBuiltInRows[i];
            var item = new LVITEMW { mask = 0x1, iItem = i, pszText = name }; // LVIF_TEXT
            SendMessageW(_builtInsList, LVM_INSERTITEMW, 0, ref item);
            var arguments = new LVITEMW { iSubItem = 1, pszText = signature };
            SendMessageW(_builtInsList, LVM_SETITEMTEXTW, i, ref arguments);
            var kindCell = new LVITEMW { iSubItem = 2, pszText = kind };
            SendMessageW(_builtInsList, LVM_SETITEMTEXTW, i, ref kindCell);
        }
        if (_shownBuiltInRows.Count > 0)
        {
            var state = new LVITEMW { stateMask = 0x3, state = 0x3 }; // LVIS_SELECTED | LVIS_FOCUSED
            SendMessageW(_builtInsList, 0x102B, 0, ref state); // LVM_SETITEMSTATE
        }
        SendMessageW(_builtInsList, WM_SETREDRAW, 1, 0);

        string source = _remoteName is null ? "SpineIDE and its plugins"
            : _remoteBuiltIns is null ? "the host, which didn't send its list" : "the host";
        SetWindowTextW(_builtInsStatus, $"{_shownBuiltInRows.Count} of {_builtInRows.Count}, from {source}. Enter or double-click inserts one and closes this window.");
    }

    private static void InsertSelectedBuiltIn()
    {
        int row = (int)SendMessageW(_builtInsList, LVM_GETNEXTITEM, -1, 0x2); // LVNI_SELECTED
        if (row < 0 || row >= _shownBuiltInRows.Count)
            return;
        if (Sci(SCI_GETREADONLY) != 0)
        {
            SetWindowTextW(_builtInsStatus, "This is the host's script, it can't be edited here.");
            return;
        }
        var (name, kind, _) = _shownBuiltInRows[row];
        bool call = kind is "function" or "type";
        int start = (int)Sci(SCI_GETSELECTIONSTART);
        Sci(SCI_REPLACESEL, 0, Utf8(call ? name + "()" : name));
        // the caret goes between the parentheses. names are plain ascii, so bytes are chars here
        if (call)
            Sci(SCI_SETSEL, start + name.Length + 1, start + name.Length + 1);
        DestroyWindow(_builtInsWindow);
        SetForegroundWindow(_window);
        SetFocus(_editor);
    }
}
