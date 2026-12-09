using Fishbone;
using Fishbone.DebugClient;
using Fishbone.Debugging;
using System.Collections;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace SpineIDE.Win32;

internal static partial class Program
{
    private const uint TVS_HASBUTTONS = 0x1, TVS_LINESATROOT = 0x4, TVS_SHOWSELALWAYS = 0x20, TVS_CHECKBOXES = 0x100, TVS_FULLROWSELECT = 0x1000;
    private const uint TVM_DELETEITEM = 0x1101, TVM_EXPAND = 0x1102, TVM_SETITEMHEIGHT = 0x111B, TVM_SETEXTENDEDSTYLE = 0x112C,
        TVM_INSERTITEMW = 0x1132, TVM_SETITEMW = 0x113F, TVM_HITTEST = 0x1111, TVM_GETITEMSTATE = 0x1127, TVS_EX_DOUBLEBUFFER = 0x4;
    private const uint TVIF_TEXT = 0x1, TVIF_STATE = 0x8, TVIF_PARAM = 0x4, TVIF_CHILDREN = 0x40, TVIS_BOLD = 0x10, TVE_EXPAND = 0x2;
    // the checkbox is the state image: 0 is none, 1 unchecked, 2 checked
    private const uint TVIS_STATEIMAGEMASK = 0xF000, Unchecked = 1 << 12, Checked = 2 << 12;
    private const int TVN_SELCHANGEDW = -451, TVN_ITEMEXPANDINGW = -454, TVN_ITEMCHANGEDW = -419;
    private static readonly IntPtr TVI_ROOT = -0x10000, TVI_LAST = -0xFFFE;
    private const uint TVS_NOHSCROLL = 0x8000, TVM_GETITEMRECT = 0x1104;
    private const uint HDS_FULLDRAG = 0x80, HDM_INSERTITEMW = 0x120A, HDM_SETITEMW = 0x120C, HDM_GETITEMRECT = 0x1207, HDI_WIDTH = 0x1, HDI_TEXT = 0x2;
    private const uint CDDS_PREPAINT = 0x1, CDDS_ITEMPREPAINT = 0x10001, CDDS_ITEMPOSTPAINT = 0x10002;
    private const int NM_CUSTOMDRAW = -12, HDN_ITEMCHANGEDW = -321, CDRF_NOTIFYPOSTPAINT = 0x10, CDRF_NOTIFYITEMDRAW = 0x20;

    // the name, type and value columns over the tree. the tree's own text stays empty: it draws the
    // checkbox, the arrow and the row's highlight, and each row's three cells are drawn after it
    private static IntPtr _variableColumns;
    private static readonly Dictionary<IntPtr, (string Name, string Type, string Value, bool Bold)> _rows = [];
    // how much of the width the name and type columns take. dragging a divider changes them
    private static double _nameColumn = 0.3, _typeColumn = 0.2;
    private static bool _sizingColumns;

    // hovering a row shows it whole, since its cells cut long text short
    private static IntPtr _variableTip, _tipItem;
    private const uint TTM_POP = 0x41C, TTM_SETMAXTIPWIDTH = 0x418, TTM_ADDTOOLW = 0x432, TTM_UPDATETIPTEXTW = 0x439;

    // what a tree item stands for. a pause hands out debug variables, whose children come from the
    // debug host. a finished run hands out the real values, whose children are read directly. a
    // watch is named after its expression, and a child by its path, like images["left"]
    private sealed class VariableNode
    {
        public required string Name { get; init; }
        public bool IsImage { get; init; }
        public bool IsWatch { get; init; }
        public FishboneDebugVariable? Debug { get; init; }
        public object? Value { get; init; }
        public bool Loaded { get; set; }
        // a final value's images, when it holds several. read the first time they're asked for
        public IReadOnlyList<(string Name, object? Value)>? Images { get; set; }
        public bool ImagesRead { get; set; }
    }

    private static readonly Dictionary<IntPtr, VariableNode> _nodes = [];
    private static IFishboneDebugClientSession? _pausedSession;
    // the finished run's configuration, so its final values can still be shown as images
    private static FishboneConfiguration? _finalConfiguration;
    private static int _nextNode = 1;
    private static VariableNode? _selectedNode;
    // the checkbox of each variable the preview can show, by name. only the first of a name gets
    // one, the same one the preview finds again after a step
    private static readonly Dictionary<string, IntPtr> _checkItems = [];
    private static readonly Dictionary<IntPtr, VariableNode> _checkNodes = [];
    // set while checkboxes change from code, so that isn't taken for a click
    private static bool _settingChecks;

    // bumped whenever the tree is refilled, so children that finish loading late are dropped
    private static int _treeVersion;

    // the images that final values were split into, made here, so they go with the tree
    private static readonly List<IDisposable> _madeImages = [];

    private static void ClearVariables()
    {
        SendMessageW(_variables, TVM_DELETEITEM, 0, TVI_ROOT);
        foreach (IDisposable image in _madeImages)
        {
            try
            {
                image.Dispose();
            }
            catch
            {
            }
        }
        _madeImages.Clear();
        _nodes.Clear();
        _rows.Clear();
        _tipItem = 0;
        _checkItems.Clear();
        _checkNodes.Clear();
        _selectedNode = null;
        _pausedSession = null;
        _finalConfiguration = null;
        _finalEnvironment = null;
        _keptImages.Clear();
        _watchLine = int.MaxValue;
        _watchRoot = 0;
        _watchNodes.Clear();
        _treeVersion++;
    }

    private static void ShowDebugVariables(FishboneDebugFrame? frame, IFishboneDebugClientSession session)
    {
        ClearVariables();
        _pausedSession = session;
        _watchLine = frame?.Line ?? int.MaxValue;
        if (frame is null)
        {
            ClearPreview();
            RefreshWatches();
            return;
        }

        foreach (FishboneDebugScope scope in frame.Scopes)
        {
            IntPtr scopeItem = InsertItem(TVI_ROOT, scope.Name, hasChildren: scope.Variables.Length > 0, node: null, bold: true);
            foreach (FishboneDebugVariable variable in scope.Variables)
                InsertDebugVariable(scopeItem, variable, checkable: true);
            SendMessageW(_variables, TVM_EXPAND, (nint)TVE_EXPAND, scopeItem);
        }

        // the preview keeps showing the same variables and watches from pause to pause
        FishboneDebugVariable[] variables = frame.Scopes.SelectMany(scope => scope.Variables).ToArray();
        RefreshWatches(() => FollowPreview(name => variables.FirstOrDefault(variable => variable.Name == name && variable.ImageHandle is not null) is { } followed
            ? new VariableNode { Name = followed.Name, IsImage = true, Debug = followed }
            : WatchToFollow(name)));
    }

    private static VariableNode? WatchToFollow(string name) => _watchNodes.GetValueOrDefault(name) is { IsImage: true } watch ? watch : null;

    // after a run without the debugger, the script's own variables. functions registered by the
    // host are left out
    private static void ShowFinalVariables(FishboneEnvironment environment, FishboneConfiguration? configuration)
    {
        ClearVariables();
        _finalConfiguration = configuration;
        _finalEnvironment = environment;
        foreach (var (name, value) in environment.Values)
            if (value is not Delegate)
                InsertLocalValue(TVI_ROOT, name, value, checkable: true);

        RefreshWatches(() => FollowPreview(name => environment.Values.TryGetValue(name, out object? shown) && configuration?.CanVisualize(shown) == true
            ? new VariableNode { Name = name, IsImage = true, Value = shown }
            : WatchToFollow(name)));
    }

    // checkable: an image the preview can show, found by its name, or by its path for one inside a
    // list, a dictionary or an image that holds several. the item shows only the last part
    private static void InsertDebugVariable(IntPtr parent, FishboneDebugVariable variable, bool checkable = false, string? path = null)
    {
        bool isImage = variable.ImageHandle is not null;
        InsertVariableItem(parent, variable.Name, variable.Type ?? "", variable.Value,
            hasChildren: variable.ChildrenHandle is not null, new VariableNode { Name = path ?? variable.Name, IsImage = isImage, Debug = variable }, checkable);
    }

    private static void InsertLocalValue(IntPtr parent, string name, object? value, bool checkable = false, string? path = null)
    {
        bool isImage = _finalConfiguration?.CanVisualize(value) == true;
        var node = new VariableNode { Name = path ?? name, IsImage = isImage, Value = value };
        InsertVariableItem(parent, name, DebugValueFormatter.FormatType(value), DebugValueFormatter.FormatValue(value),
            hasChildren: value is IDictionary or (IEnumerable and not string) || LocalImages(node) is not null, node, checkable);
    }

    // the images a final value holds, when it holds several, from the run's visualizers
    private static IReadOnlyList<(string Name, object? Value)>? LocalImages(VariableNode node)
    {
        if (node.ImagesRead || !node.IsImage || node.Debug is not null)
            return node.Images;
        node.ImagesRead = true;
        try
        {
            if (_finalConfiguration?.ImageChildren(node.Value) is { } images)
            {
                _madeImages.AddRange(images.Select(image => image.Value).OfType<IDisposable>());
                node.Images = images.Count > 0 ? images : null;
            }
        }
        catch
        {
            // a visualizer that fails just leaves it one image
        }
        return node.Images;
    }

    // where a child is found again, like images["left"] or stack[2]. a watch that isn't a plain
    // path goes in parentheses
    private static string ChildPath(string parent, string child) => (PlainPath().IsMatch(parent) ? parent : $"({parent})") + child;

    [GeneratedRegex(@"^[A-Za-z_]\w*(\.[A-Za-z_]\w*|\[(""([^""\\]|\\.)*""|-?\d+)\])*$")]
    private static partial Regex PlainPath();

    // an image the preview can show gets a checkbox, checked when the preview has it
    private static void InsertVariableItem(IntPtr parent, string name, string type, string value, bool hasChildren, VariableNode node, bool checkable)
    {
        if (!checkable || !node.IsImage || _checkItems.ContainsKey(node.Name))
        {
            InsertItem(parent, name, hasChildren, node, type: type, value: value);
            return;
        }
        IntPtr item = InsertItem(parent, name, hasChildren, node, check: _previewNames.Contains(node.Name), type: type, value: value);
        _checkItems[node.Name] = item;
        _checkNodes[item] = node;
    }

    // a double-click on the checkbox itself is the tree's, which toggles it on the first click
    private static void ToggleDoubleClicked()
    {
        uint position = GetMessagePos();
        var hit = new TVHITTESTINFO { pt = new POINT { x = (short)(position & 0xFFFF), y = (short)(position >> 16) } };
        ScreenToClient(_variables, ref hit.pt);
        SendMessageW(_variables, TVM_HITTEST, 0, ref hit);
        if ((hit.flags & 0x40) != 0 || !_checkNodes.TryGetValue(hit.hItem, out VariableNode? node)) // TVHT_ONITEMSTATEICON
            return;
        bool isChecked = ((uint)SendMessageW(_variables, TVM_GETITEMSTATE, hit.hItem, (nint)TVIS_STATEIMAGEMASK) & TVIS_STATEIMAGEMASK) != Checked;
        SetCheckState(hit.hItem, isChecked ? Checked : Unchecked);
        CheckPreview(node, isChecked);
    }

    private static void SetChecked(string name, bool isChecked)
    {
        if (_checkItems.TryGetValue(name, out IntPtr item))
            SetCheckState(item, isChecked ? Checked : Unchecked);
    }

    // 0 takes the checkbox off
    private static void SetCheckState(IntPtr item, uint state)
    {
        var change = new TVITEMW { mask = TVIF_STATE, hItem = item, state = state, stateMask = TVIS_STATEIMAGEMASK };
        bool setting = _settingChecks;
        _settingChecks = true;
        SendMessageW(_variables, TVM_SETITEMW, 0, ref change);
        _settingChecks = setting;
    }

    // the type is left out when the value already says it, like an object shown by its type name
    // check is null for an item without a checkbox. after is where it goes, last by default. a row
    // with no type and no value, like a scope, has its name across all the columns
    private static IntPtr InsertItem(IntPtr parent, string name, bool hasChildren, VariableNode? node, bool bold = false, bool? check = null,
        IntPtr? after = null, string type = "", string value = "")
    {
        string text = "";
        IntPtr id = 0;
        if (node is not null)
        {
            id = _nextNode++;
            _nodes[id] = node;
        }
        // the tree copies the text, so it can be freed right after
        IntPtr textPointer = Marshal.StringToHGlobalUni(text);
        try
        {
            var insert = new TVINSERTSTRUCTW
            {
                hParent = parent,
                hInsertAfter = after ?? TVI_LAST,
                item = new TVITEMW
                {
                    mask = TVIF_TEXT | TVIF_PARAM | TVIF_CHILDREN | TVIF_STATE,
                    state = (bold ? TVIS_BOLD : 0) | (check is null ? 0 : check.Value ? Checked : Unchecked),
                    stateMask = TVIS_BOLD | TVIS_STATEIMAGEMASK,
                    pszText = textPointer,
                    cChildren = hasChildren ? 1 : 0,
                    lParam = id
                }
            };
            _settingChecks = true;
            IntPtr item = SendMessageW(_variables, TVM_INSERTITEMW, 0, ref insert);
            _rows[item] = (name, type, value, bold);
            // the tree gives every new item a checkbox, so one without has its taken off
            if (check is null)
                SetCheckState(item, 0);
            return item;
        }
        finally
        {
            _settingChecks = false;
            Marshal.FreeHGlobal(textPointer);
        }
    }

    private static void CreateVariableColumns()
    {
        _variableColumns = CreateChild("SysHeader32", "", WS_CHILD | WS_VISIBLE | HDS_FULLDRAG, 0);
        foreach (string title in new[] { "Name", "Type", "Value" })
        {
            var column = new HDITEMW { mask = HDI_TEXT | HDI_WIDTH, pszText = title, cxy = 100 };
            SendMessageW(_variableColumns, HDM_INSERTITEMW, 99, ref column); // past the end, so it goes last
        }

        // TTS_ALWAYSTIP | TTS_NOPREFIX. the tip watches the tree's mouse itself (TTF_SUBCLASS)
        _variableTip = CreateWindowExW(0x8, "tooltips_class32", "", 0x80000000 | 0x1 | 0x2, 0, 0, 0, 0, _window, 0, IntPtr.Zero, IntPtr.Zero);
        var tool = VariableTool("");
        SendMessageW(_variableTip, TTM_ADDTOOLW, 0, ref tool);
    }

    // TTF_IDISHWND | TTF_SUBCLASS: the whole tree is one tool
    private static TOOLINFOW VariableTool(string text) =>
        new() { cbSize = (uint)Marshal.SizeOf<TOOLINFOW>(), uFlags = 0x1 | 0x10, hwnd = _window, uId = _variables, lpszText = text };

    // the mouse moved over the tree: a new row gets its own tip, and one without values gets none
    private static void OnVariablesMouseMove(IntPtr lParam)
    {
        var hit = new TVHITTESTINFO { pt = new POINT { x = (short)(lParam & 0xFFFF), y = (short)((lParam >> 16) & 0xFFFF) } };
        IntPtr item = SendMessageW(_variables, TVM_HITTEST, 0, ref hit);
        if (item == _tipItem)
            return;
        _tipItem = item;
        string text = _rows.TryGetValue(item, out var row) ? (row.Type, row.Value) switch
        {
            ("", "") => "",
            ("", _) => $"{row.Name} = {row.Value}",
            _ => $"{row.Name} = {row.Value}   ({row.Type})",
        } : "";
        SendMessageW(_variableTip, TTM_POP, 0, 0);
        SendMessageW(_variableTip, TTM_SETMAXTIPWIDTH, 0, Scale(600));
        var tool = VariableTool(text);
        SendMessageW(_variableTip, TTM_UPDATETIPTEXTW, 0, ref tool);
    }

    private static void SizeVariableColumns(int width)
    {
        int name = (int)(width * _nameColumn), type = (int)(width * _typeColumn);
        _sizingColumns = true;
        foreach (var (index, size) in new[] { (0, name), (1, type), (2, width - name - type) })
        {
            var column = new HDITEMW { mask = HDI_WIDTH, cxy = size };
            SendMessageW(_variableColumns, HDM_SETITEMW, index, ref column);
        }
        _sizingColumns = false;
    }

    // a divider was dragged: remember the new split and redraw the rows to match. every column
    // keeps some room, so a divider can't be lost past the edge
    private static void OnVariableColumnsNotification(IntPtr lParam)
    {
        if (Marshal.PtrToStructure<NMHDR>(lParam).code != HDN_ITEMCHANGEDW || _sizingColumns)
            return;
        GetClientRect(_variableColumns, out RECT client);
        if (client.right > 0)
        {
            _nameColumn = Math.Clamp(ColumnRight(0) / (double)client.right, 0.05, 0.85);
            _typeColumn = Math.Clamp((ColumnRight(1) - ColumnRight(0)) / (double)client.right, 0, 0.9 - _nameColumn);
            SizeVariableColumns(client.right);
        }
        InvalidateRect(_variables, IntPtr.Zero, true);
    }

    private static int ColumnRight(int index)
    {
        var rect = new RECT();
        SendMessageW(_variableColumns, HDM_GETITEMRECT, index, ref rect);
        return rect.right;
    }

    // the tree draws the row, then this draws its cells over it
    private static nint DrawVariableRow(IntPtr lParam)
    {
        var draw = Marshal.PtrToStructure<NMCUSTOMDRAW>(lParam);
        if (draw.dwDrawStage == CDDS_PREPAINT)
            return CDRF_NOTIFYITEMDRAW;
        if (draw.dwDrawStage == CDDS_ITEMPREPAINT)
            return CDRF_NOTIFYPOSTPAINT;
        if (draw.dwDrawStage != CDDS_ITEMPOSTPAINT || !_rows.TryGetValue(draw.dwItemSpec, out var row))
            return 0;

        // the tree reads the item out of the rect it's given, and answers with where its text goes,
        // past the indent, the arrow and the checkbox
        long item = draw.dwItemSpec;
        var label = new RECT { left = (int)item, top = (int)(item >> 32) };
        SendMessageW(_variables, TVM_GETITEMRECT, 1, ref label);
        GetClientRect(_variables, out RECT client);
        bool nameOnly = row.Type.Length == 0 && row.Value.Length == 0;
        // a name column narrower than the row's indent and checkbox pushes the cells right, not over them
        int nameRight = nameOnly ? client.right : Math.Max(ColumnRight(0), label.left), typeRight = Math.Max(ColumnRight(1), nameRight);

        IntPtr font = SelectObject(draw.hdc, row.Bold ? _treeBoldFont : _treeFont);
        SetBkMode(draw.hdc, 1); // TRANSPARENT, so the row's highlight shows through
        uint text = GetSysColor(8); // COLOR_WINDOWTEXT
        DrawCell(draw, row.Name, label.left, nameRight, text);
        if (!nameOnly)
        {
            DrawCell(draw, row.Type, nameRight, typeRight, 0x808080);
            DrawCell(draw, row.Value, typeRight, client.right, text);
        }
        SelectObject(draw.hdc, font);
        return 0;
    }

    private static void DrawCell(NMCUSTOMDRAW draw, string text, int left, int right, uint color)
    {
        var cell = new RECT { left = left + Scale(4), top = draw.rc.top, right = right - Scale(4), bottom = draw.rc.bottom };
        if (text.Length == 0 || cell.right <= cell.left)
            return;
        SetTextColor(draw.hdc, color);
        DrawTextW(draw.hdc, text, text.Length, ref cell, 0x20 | 0x4 | 0x800 | 0x8000); // DT_SINGLELINE | DT_VCENTER | DT_NOPREFIX | DT_END_ELLIPSIS
    }

    // checking an image adds it to the preview, and so does double-clicking its row. children
    // load the first time an item opens
    private static nint OnVariablesNotification(IntPtr lParam)
    {
        int code = Marshal.PtrToStructure<NMHDR>(lParam).code;
        if (code == NM_CUSTOMDRAW)
            return DrawVariableRow(lParam);
        if (code == NM_DBLCLK)
        {
            ToggleDoubleClicked();
            return 0;
        }
        if (code == TVN_ITEMCHANGEDW)
        {
            // a click on the checkbox, or the space key. space on an item without one gives it one,
            // which is taken off again
            var change = Marshal.PtrToStructure<NMTVITEMCHANGE>(lParam);
            uint before = change.uStateOld & TVIS_STATEIMAGEMASK, after = change.uStateNew & TVIS_STATEIMAGEMASK;
            if (_settingChecks || before == after)
                return 0;
            if (_checkNodes.TryGetValue(change.hItem, out VariableNode? checkedNode))
                CheckPreview(checkedNode, after == Checked);
            else
                SetCheckState(change.hItem, 0);
            return 0;
        }
        if (code == TVN_KEYDOWN)
        {
            OnVariablesKeyDown(lParam);
            return 0;
        }
        var notification = Marshal.PtrToStructure<NMTREEVIEWW>(lParam);
        if (code == TVN_SELCHANGEDW)
        {
            _selectedNode = _nodes.GetValueOrDefault(notification.itemNew.lParam);
            return 0;
        }
        if (code != TVN_ITEMEXPANDINGW || notification.action != TVE_EXPAND)
            return 0;
        if (!_nodes.TryGetValue(notification.itemNew.lParam, out VariableNode? node) || node.Loaded)
            return 0;

        node.Loaded = true;
        IntPtr item = notification.itemNew.hItem;
        if (node.Debug?.ChildrenHandle is { } handle && _pausedSession is { } session)
            LoadDebugChildren(item, session, handle, node.Name);
        else if (LocalImages(node) is { } images)
            foreach (var (name, value) in images)
                InsertLocalValue(item, name, value, checkable: true, ChildPath(node.Name, name));
        else if (node.Value is IDictionary dictionary)
            foreach (DictionaryEntry entry in dictionary)
            {
                string name = $"[{DebugValueFormatter.FormatDictionaryKey(entry.Key)}]";
                InsertLocalValue(item, name, entry.Value, checkable: true, ChildPath(node.Name, name));
            }
        else if (node.Value is IEnumerable values)
        {
            int index = 0;
            foreach (object? value in values)
            {
                string name = $"[{index++}]";
                InsertLocalValue(item, name, value, checkable: true, ChildPath(node.Name, name));
            }
        }
        return 0;
    }

    private static async void LoadDebugChildren(IntPtr item, IFishboneDebugClientSession session, FishboneVariableHandle handle, string parent)
    {
        int version = _treeVersion;
        try
        {
            IReadOnlyList<FishboneDebugVariable> children = await session.GetVariablesAsync(handle);
            Post(() =>
            {
                if (version != _treeVersion)
                    return;
                foreach (FishboneDebugVariable child in children)
                    InsertDebugVariable(item, child, checkable: true, ChildPath(parent, child.Name));
                SendMessageW(_variables, TVM_EXPAND, (nint)TVE_EXPAND, item);
            });
        }
        catch (InvalidOperationException)
        {
            // the script moved on, so the debug host no longer has these values
            Post(() =>
            {
                if (version == _treeVersion)
                    InsertItem(item, "(gone, the script continued)", hasChildren: false, node: null);
            });
        }
    }
}
