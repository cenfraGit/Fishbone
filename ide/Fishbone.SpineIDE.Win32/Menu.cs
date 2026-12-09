using SpineIDE.Services;
using SpineIDE.Views.Editor;

namespace SpineIDE.Win32;

internal static partial class Program
{
    private const uint MF_STRING = 0x0, MF_POPUP = 0x10, MF_SEPARATOR = 0x800;

    // menu command ids. the run and debug buttons share theirs
    private const int CommandNew = 100, CommandOpen = 101, CommandSave = 102, CommandSaveAs = 103, CommandExit = 104,
        CommandContinue = 110, CommandPause = 111, CommandStop = 112, CommandStepOver = 113, CommandStepInto = 114,
        CommandStepOut = 115, CommandBreakpoint = 116, CommandFullScreen = 120, CommandUncheckAll = 121, CommandToggleComment = 122, CommandSampleFirst = 1000, CommandSnippetFirst = 2000;

    // the insert menu's snippets in menu order, so a command id is an index into them
    private static readonly FishboneSnippet[] Snippets = FishboneSnippets.Groups.SelectMany(group => group).ToArray();

    private static IntPtr CreateMainMenu()
    {
        IntPtr file = CreatePopupMenu();
        AppendMenuW(file, MF_STRING, CommandNew, "&New\tCtrl+N");
        AppendMenuW(file, MF_STRING, CommandOpen, "&Open...\tCtrl+O");
        AppendMenuW(file, MF_STRING, CommandSave, "&Save\tCtrl+S");
        AppendMenuW(file, MF_STRING, CommandSaveAs, "Save &As...\tCtrl+Shift+S");
        AppendMenuW(file, MF_SEPARATOR, 0, null);
        AppendMenuW(file, MF_STRING, CommandExit, "E&xit");

        IntPtr debug = CreatePopupMenu();
        AppendMenuW(debug, MF_STRING, RunButtonId, "&Run\tCtrl+F5");
        AppendMenuW(debug, MF_STRING, DebugButtonId, "&Debug\tF5");
        AppendMenuW(debug, MF_STRING, CommandContinue, "&Continue\tF5");
        AppendMenuW(debug, MF_STRING, CommandPause, "&Pause");
        AppendMenuW(debug, MF_STRING, CommandStop, "S&top\tShift+F5");
        AppendMenuW(debug, MF_SEPARATOR, 0, null);
        AppendMenuW(debug, MF_STRING, CommandStepOver, "Step &Over\tF10");
        AppendMenuW(debug, MF_STRING, CommandStepInto, "Step &Into\tF11");
        AppendMenuW(debug, MF_STRING, CommandStepOut, "Step O&ut\tShift+F11");
        AppendMenuW(debug, MF_SEPARATOR, 0, null);
        AppendMenuW(debug, MF_STRING, CommandBreakpoint, "Toggle &Breakpoint\tF9");

        IntPtr edit = CreatePopupMenu();
        AppendMenuW(edit, MF_STRING, CommandUndo, "&Undo\tCtrl+Z");
        AppendMenuW(edit, MF_STRING, CommandRedo, "&Redo\tCtrl+Y");
        AppendMenuW(edit, MF_SEPARATOR, 0, null);
        AppendMenuW(edit, MF_STRING, CommandCut, "Cu&t\tCtrl+X");
        AppendMenuW(edit, MF_STRING, CommandCopy, "&Copy\tCtrl+C");
        AppendMenuW(edit, MF_STRING, CommandPaste, "&Paste\tCtrl+V");
        AppendMenuW(edit, MF_STRING, CommandSelectAll, "Select &All\tCtrl+A");
        AppendMenuW(edit, MF_SEPARATOR, 0, null);
        AppendMenuW(edit, MF_STRING, CommandFind, "&Find...\tCtrl+F");
        AppendMenuW(edit, MF_STRING, CommandFindNext, "Find &Next\tF3");
        AppendMenuW(edit, MF_STRING, CommandFindPrevious, "Find Pre&vious\tShift+F3");
        AppendMenuW(edit, MF_STRING, CommandReplace, "R&eplace...\tCtrl+H");
        AppendMenuW(edit, MF_STRING, CommandGoToLine, "&Go to Line...\tCtrl+G");
        AppendMenuW(edit, MF_SEPARATOR, 0, null);
        AppendMenuW(edit, MF_STRING, CommandToggleComment, "Toggle C&omment\tCtrl+/");
        AppendMenuW(edit, MF_STRING, CommandMoveLineUp, "Move Line U&p\tAlt+Up");
        AppendMenuW(edit, MF_STRING, CommandMoveLineDown, "Move Line Do&wn\tAlt+Down");

        IntPtr insert = CreatePopupMenu();
        int snippet = CommandSnippetFirst;
        foreach (var group in FishboneSnippets.Groups)
        {
            if (snippet > CommandSnippetFirst)
                AppendMenuW(insert, MF_SEPARATOR, 0, null);
            foreach (var item in group)
                AppendMenuW(insert, MF_STRING, snippet++, item.Name);
        }
        AppendMenuW(insert, MF_SEPARATOR, 0, null);
        AppendMenuW(insert, MF_STRING, CommandBuiltIns, "&Browse built-ins...\tCtrl+.");
        AppendMenuW(insert, MF_STRING, CommandPlugins, "Manage &plugins...");

        IntPtr samples = CreatePopupMenu();
        for (int i = 0; i < SampleCatalog.Samples.Count; i++)
            AppendMenuW(samples, MF_STRING, CommandSampleFirst + i, SampleCatalog.Samples[i].DisplayName);
        IntPtr help = CreatePopupMenu();
        AppendMenuW(help, MF_POPUP, samples, "&Samples");

        IntPtr menu = CreateMenu();
        AppendMenuW(menu, MF_POPUP, file, "&File");
        AppendMenuW(menu, MF_POPUP, edit, "&Edit");
        AppendMenuW(menu, MF_POPUP, insert, "&Insert");
        AppendMenuW(menu, MF_POPUP, debug, "&Debug");
        AppendMenuW(menu, MF_POPUP, help, "&Help");
        return menu;
    }

    // menu clicks, button clicks and shortcuts all end up here
    private static void RunCommand(int command)
    {
        switch (command)
        {
            case CommandNew: NewFile(); break;
            case CommandOpen: OpenFile(); break;
            case CommandSave: Save(); break;
            case CommandSaveAs: SaveAs(); break;
            case CommandExit: SendMessageW(_window, WM_CLOSE, 0, 0); break;
            case CommandPlugins: OpenPlugins(); break;
            case CommandBuiltIns: OpenBuiltIns(); break;
            case RunButtonId: Run(); break;
            case DebugButtonId: DebugOrContinue(); break;
            case CommandContinue: Resume(_session.ContinueAsync); break;
            case CommandPause: if (_running && !_paused) _ = _session.PauseAsync(); break;
            case CommandStop: StopSession(); break;
            case CommandStepOver: Resume(_session.StepOverAsync); break;
            case CommandStepInto: Resume(_session.StepIntoAsync); break;
            case CommandStepOut: Resume(_session.StepOutAsync); break;
            case CommandBreakpoint: ToggleBreakpoint(CaretLine()); break;
            case CommandFullScreen: ShowFullScreen(); break;
            case CommandUncheckAll: UncheckAll(); break;
            case CommandToggleComment: ToggleComment(); break;
            case CommandUndo: Sci(SCI_UNDO); break;
            case CommandRedo: Sci(SCI_REDO); break;
            case CommandCut: Sci(SCI_CUT); break;
            case CommandCopy: Sci(SCI_COPY); break;
            case CommandPaste: Sci(SCI_PASTE); break;
            case CommandSelectAll: Sci(SCI_SELECTALL); break;
            case CommandFind: OpenFind(replace: false); break;
            case CommandReplace: OpenFind(replace: true); break;
            case CommandFindNext: FindNext(down: true); break;
            case CommandFindPrevious: FindNext(down: false); break;
            case CommandGoToLine: OpenGoToLine(); break;
            case CommandMoveLineUp: Sci(SCI_MOVESELECTEDLINESUP); break;
            case CommandMoveLineDown: Sci(SCI_MOVESELECTEDLINESDOWN); break;
            case >= CommandSnippetFirst when command - CommandSnippetFirst < Snippets.Length:
                InsertSnippet(Snippets[command - CommandSnippetFirst]);
                break;
            case >= CommandSampleFirst when command - CommandSampleFirst < SampleCatalog.Samples.Count:
                OpenSample(command - CommandSampleFirst);
                break;
        }
    }
}
