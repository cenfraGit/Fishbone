using System.Runtime.InteropServices;
using System.Text;

namespace SpineIDE.Win32;

// find and replace with the windows find/replace dialogs, and go to line in a box on the status bar
internal static partial class Program
{
    private const int CommandFind = 125, CommandFindNext = 126, CommandFindPrevious = 127, CommandReplace = 128, CommandGoToLine = 129;
    private const uint FR_DOWN = 0x1, FR_WHOLEWORD = 0x2, FR_MATCHCASE = 0x4, FR_FINDNEXT = 0x8, FR_REPLACE = 0x10, FR_REPLACEALL = 0x20,
        FR_DIALOGTERM = 0x40;
    private const uint SCI_BEGINUNDOACTION = 2078, SCI_ENDUNDOACTION = 2079, SCI_SCROLLCARET = 2169, SCI_GOTOLINE = 2024;
    private const int FindBufferChars = 512;
    private const int CommandUndo = 130, CommandRedo = 131, CommandCut = 132, CommandCopy = 133, CommandPaste = 134, CommandSelectAll = 135,
        CommandMoveLineUp = 136, CommandMoveLineDown = 137;
    private const uint SCI_UNDO = 2176, SCI_REDO = 2011, SCI_CUT = 2177, SCI_COPY = 2178, SCI_PASTE = 2179, SCI_SELECTALL = 2013,
        SCI_MOVESELECTEDLINESUP = 2620, SCI_MOVESELECTEDLINESDOWN = 2621;

    private static readonly uint _findMessage = RegisterWindowMessageW("commdlg_FindReplace");
    // the dialog keeps a pointer to the FINDREPLACEW and its text buffers while it's open, so they live in native memory
    private static readonly IntPtr _findWhat = Marshal.AllocHGlobal(FindBufferChars * 2), _replaceWith = Marshal.AllocHGlobal(FindBufferChars * 2);
    private static readonly IntPtr _findReplace = Marshal.AllocHGlobal(Marshal.SizeOf<FINDREPLACEW>());
    private static IntPtr _findDialog, _goToInput;
    private static string _lastFind = "";
    private static uint _lastFindFlags = FR_DOWN;

    private static void OpenFind(bool replace)
    {
        if (_findDialog != 0)
            DestroyWindow(_findDialog);

        // a selection on one line is what you most likely want to find
        int start = (int)Sci(SCI_GETSELECTIONSTART), end = (int)Sci(SCI_GETSELECTIONEND);
        if (start != end && Sci(SCI_LINEFROMPOSITION, start) == Sci(SCI_LINEFROMPOSITION, end))
            _lastFind = Encoding.UTF8.GetString(GetEditorBytes()[start..end]);
        WriteFindBuffer(_findWhat, _lastFind);
        WriteFindBuffer(_replaceWith, "");

        Marshal.StructureToPtr(new FINDREPLACEW
        {
            lStructSize = (uint)Marshal.SizeOf<FINDREPLACEW>(),
            hwndOwner = _window,
            Flags = _lastFindFlags & (FR_DOWN | FR_WHOLEWORD | FR_MATCHCASE),
            lpstrFindWhat = _findWhat,
            lpstrReplaceWith = _replaceWith,
            wFindWhatLen = FindBufferChars,
            wReplaceWithLen = FindBufferChars,
        }, _findReplace, false);
        _findDialog = replace ? ReplaceTextW(_findReplace) : FindTextW(_findReplace);
    }

    private static void WriteFindBuffer(IntPtr buffer, string text)
    {
        char[] chars = (text.Length < FindBufferChars ? text : text[..(FindBufferChars - 1)]).Append('\0').ToArray();
        Marshal.Copy(chars, 0, buffer, chars.Length);
    }

    // what the dialog sends to its owner: a button was pressed, or it closed
    private static void OnFindMessage()
    {
        var request = Marshal.PtrToStructure<FINDREPLACEW>(_findReplace);
        if ((request.Flags & FR_DIALOGTERM) != 0)
        {
            // the main window gets focus back, not the editor, so typing would go nowhere
            _findDialog = 0;
            SetFocus(_editor);
            return;
        }
        _lastFind = Marshal.PtrToStringUni(_findWhat) ?? "";
        _lastFindFlags = request.Flags;
        string replacement = Marshal.PtrToStringUni(_replaceWith) ?? "";
        if ((request.Flags & FR_REPLACEALL) != 0)
            ReplaceAll(replacement);
        else if ((request.Flags & FR_REPLACE) != 0)
            ReplaceAndFindNext(replacement);
        else if ((request.Flags & FR_FINDNEXT) != 0)
            FindNext((request.Flags & FR_DOWN) != 0);
    }

    private static void FindNext(bool down)
    {
        if (_lastFind.Length == 0)
        {
            OpenFind(replace: false);
            return;
        }
        byte[] needle = Encoding.UTF8.GetBytes(_lastFind);
        int length = (int)Sci(SCI_GETTEXTLENGTH);
        int start = (int)Sci(SCI_GETSELECTIONSTART), end = (int)Sci(SCI_GETSELECTIONEND);
        Sci(SCI_SETSEARCHFLAGS, SearchFlags());

        // from the selection to the end (or the start, going up), then around from the other end
        int found = Search(needle, down ? end : start, down ? length : 0);
        if (found < 0)
            found = Search(needle, down ? 0 : length, down ? end : start);
        if (found < 0)
        {
            MessageBeep(0);
            SetWindowTextW(_status, $"can't find \"{_lastFind}\"");
            return;
        }
        int foundEnd = (int)Sci(SCI_GETTARGETEND);
        Sci(SCI_SETSEL, found, foundEnd);
        Sci(SCI_ENSUREVISIBLEENFORCEPOLICY, Sci(SCI_LINEFROMPOSITION, found));
        Sci(SCI_SCROLLCARET);
        SetWindowTextW(_status, "");
    }

    // a target range that ends before it starts searches backwards
    private static int Search(byte[] needle, int from, int to)
    {
        Sci(SCI_SETTARGETRANGE, from, to);
        return (int)Sci(SCI_SEARCHINTARGET, needle.Length, needle);
    }

    private static nint SearchFlags() =>
        ((_lastFindFlags & FR_MATCHCASE) != 0 ? 4 : 0) | ((_lastFindFlags & FR_WHOLEWORD) != 0 ? 2 : 0); // SCFIND_MATCHCASE, SCFIND_WHOLEWORD

    private static bool CanEdit()
    {
        if (Sci(SCI_GETREADONLY) == 0)
            return true;
        MessageBeep(0);
        SetWindowTextW(_status, "this is the host's script, it can't be edited here");
        return false;
    }

    // replaces the selection when it's a match, then moves to the next one
    private static void ReplaceAndFindNext(string replacement)
    {
        if (!CanEdit())
            return;
        int start = (int)Sci(SCI_GETSELECTIONSTART), end = (int)Sci(SCI_GETSELECTIONEND);
        byte[] needle = Encoding.UTF8.GetBytes(_lastFind);
        Sci(SCI_SETSEARCHFLAGS, SearchFlags());
        if (start != end && Search(needle, start, end) == start && (int)Sci(SCI_GETTARGETEND) == end)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(replacement);
            Sci(SCI_REPLACETARGET, bytes.Length, bytes);
            Sci(SCI_SETSEL, start + bytes.Length, start + bytes.Length);
        }
        FindNext(down: true);
    }

    private static void ReplaceAll(string replacement)
    {
        if (!CanEdit())
            return;
        byte[] needle = Encoding.UTF8.GetBytes(_lastFind), bytes = Encoding.UTF8.GetBytes(replacement);
        Sci(SCI_SETSEARCHFLAGS, SearchFlags());
        int count = 0;
        // one undo step for all of them
        Sci(SCI_BEGINUNDOACTION);
        for (int from = 0; Search(needle, from, (int)Sci(SCI_GETTEXTLENGTH)) is var found and >= 0; count++)
        {
            Sci(SCI_REPLACETARGET, bytes.Length, bytes);
            from = found + bytes.Length;
        }
        Sci(SCI_ENDUNDOACTION);
        if (count == 0)
            MessageBeep(0);
        SetWindowTextW(_status, count == 0 ? $"can't find \"{_lastFind}\"" : $"replaced {count} occurrence{(count == 1 ? "" : "s")}");
    }

    // a small box over the left of the status bar. enter goes, escape or a click elsewhere closes it
    private static void OpenGoToLine()
    {
        if (_goToInput == 0)
        {
            _goToInput = CreateWindowExW(0, "EDIT", "", WS_CHILD | WS_BORDER | ES_AUTOHSCROLL | 0x2000, // ES_NUMBER
                0, 0, 0, 0, _status, 0, IntPtr.Zero, IntPtr.Zero);
            SendMessageW(_goToInput, WM_SETFONT, _guiFont, 1);
        }
        GetClientRect(_status, out RECT bar);
        int lines = (int)Sci(SCI_GETLINECOUNT);
        SendMessageW(_goToInput, 0x1501, 1, $"go to line (1-{lines})"); // EM_SETCUEBANNER
        SetWindowTextW(_goToInput, "");
        MoveWindow(_goToInput, Scale(2), Scale(2), Scale(200), bar.bottom - Scale(4), true);
        ShowWindow(_goToInput, 5); // SW_SHOW
        SetFocus(_goToInput);
    }

    private static void CloseGoToLine()
    {
        ShowWindow(_goToInput, 0);
        SetFocus(_editor);
    }

    private static void GoToTypedLine()
    {
        var text = new StringBuilder(16);
        GetWindowTextW(_goToInput, text, text.Capacity);
        CloseGoToLine();
        if (!int.TryParse(text.ToString(), out int line))
            return;
        line = Math.Clamp(line, 1, (int)Sci(SCI_GETLINECOUNT)) - 1;
        Sci(SCI_ENSUREVISIBLEENFORCEPOLICY, line);
        Sci(SCI_GOTOLINE, line);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct FINDREPLACEW
    {
        public uint lStructSize;
        public IntPtr hwndOwner, hInstance;
        public uint Flags;
        public IntPtr lpstrFindWhat, lpstrReplaceWith;
        public ushort wFindWhatLen, wReplaceWithLen;
        public IntPtr lCustData, lpfnHook, lpTemplateName;
    }

    [DllImport("comdlg32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindTextW(IntPtr findReplace);

    [DllImport("comdlg32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr ReplaceTextW(IntPtr findReplace);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessageW(string name);

    [DllImport("user32.dll")]
    private static extern bool MessageBeep(uint type);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hwnd);
}
