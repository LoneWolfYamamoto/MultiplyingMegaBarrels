// The settings screens that other plugins draw themselves (IPlugin.OnImGuiRender), shown inside this menu's right pane.
//
// Which mods: every plugin this menu does not know, the mods with this menu built in but no entry here, and the supported mods of
// Entries.cs that are marked OwnScreen.
// When: only for the selected mod, only while the window is open, on the render thread.
// Safety:
//   - Right before the call the loader is asked again whether that very instance is still loaded. IPlugin.GetInstance takes
//     the lock the loader holds for the whole of an unload, so a plugin that is being unloaded, or already is, is not called.
//     (An unload that begins while the screen is being drawn cannot be held back. The loader's own menu has the same limit.)
//   - An exception is caught, and that instance is not called again. A DLL loaded again while the game runs is a new
//     instance and is tried again.
//   - Whatever the screen left open in ImGui (windows, child regions, tables, trees, pushed colors, ids ...), with or without
//     an exception, is closed right after the call, so the rest of this menu and the other windows are drawn as usual.
#nullable disable
using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Numerics;
using ImGuiNET;
using SharpPluginLoader.Core;

namespace EmbeddedModMenu
{
    internal sealed partial class Menu
    {
        private static readonly Txt TxtOwnHeading = T("This mod's own screen", "この MOD 自身の画面");
        private static readonly Txt TxtOwnBroken =
            T("The rest of this mod's settings stopped with an error. Restart the game to see them again.",
              "この MOD の残りの設定は、エラーで止まりました。ゲームを起動し直すと、また出ます。");
        private static readonly Txt TxtOwnOff =
            T("Turn the mod on to see its own screen.", "この MOD を入れると、MOD 自身の画面が出ます。");
        private static readonly object True = true;

        // weak tables: a plugin class or instance that was unloaded (a DLL reloaded while the game runs) is not kept alive
        private readonly ConditionalWeakTable<Type, object> _ownGuiOf = new();         // class -> boxed bool
        private readonly ConditionalWeakTable<IPlugin, object> _ownGuiBroken = new();  // instances whose screen is not called again

        // true when the class (or a base class) implements IPlugin.OnImGuiRender itself; the interface's own default does not
        // count (it throws)
        private static bool HasOwnGui(Type t)
        {
            try
            {
                var map = t.GetInterfaceMap(typeof(IPlugin));
                for (int i = 0; i < map.InterfaceMethods.Length; i++)
                {
                    var m = map.InterfaceMethods[i];
                    if (m.Name != nameof(IPlugin.OnImGuiRender) || m.GetParameters().Length != 0) continue;
                    var target = map.TargetMethods[i];
                    return target?.DeclaringType != null && !target.DeclaringType.IsInterface;
                }
            }
            catch { }
            return false;
        }

        // called only from DrawEntry, that is for the selected mod while the window is open
        private void DrawOwnGui(Entry en)
        {
            var inst = en.Inst;   // set by the game thread; null while the mod is not loaded
            if (inst == null || _stopped) return;
            var t = inst.GetType();
            bool has;
            if (_ownGuiOf.TryGetValue(t, out var boxed)) has = (bool)boxed;
            else
            {
                has = HasOwnGui(t);
                _ownGuiOf.AddOrUpdate(t, has);
                Write($"{en.PluginName}: {(has ? "has its own settings screen (OnImGuiRender); drawn in the right pane" : "no own settings screen")}");
            }
            if (!has) return;
            ImGui.Separator();
            ImGui.Spacing();
            if (en.Generic) ImGui.TextUnformatted(TxtOwnHeading.S);
            if (_ownGuiBroken.TryGetValue(inst, out _)) { Ui.Warn(TxtOwnBroken.S); return; }
            // an unknown mod is not called while its events are switched off in this menu
            if (en.Generic && ValueFor(en.Rows[0]) <= 0.5f) { Ui.Note(TxtOwnOff.S); return; }

            // The screen gets an id and a child region of its own, so its ids cannot clash with this menu's. The screens of this author's
            // mods are made for this place (Ui.InMenu): no frame around them, they go on where the rows above end
            IntPtr pane = GuiStack.Window;
            ImGui.PushID("owngui");
            bool visible = ImGui.BeginChild("##owngui", new Vector2(0, 0), (en.Generic ? ImGuiChildFlags.Border : ImGuiChildFlags.None) | ImGuiChildFlags.AutoResizeY);
            IntPtr child = GuiStack.Window;
            try
            {
                if (visible && ReferenceEquals(InstanceOf(en), inst))
                {
                    AppDomain.CurrentDomain.SetData(EmbeddedMenu.InMenuKey, True);
                    try { inst.OnImGuiRender(); }
                    finally { AppDomain.CurrentDomain.SetData(EmbeddedMenu.InMenuKey, null); }
                    WriteOnce("owngui:" + en.PluginName, $"{en.PluginName}: its own settings screen was drawn once without an error");
                }
            }
            catch (Exception e)
            {
                _ownGuiBroken.AddOrUpdate(inst, null);
                Warn($"{en.PluginName}: its own settings screen threw {Msg(e)}; it is not called again for this instance");
            }
            bool balanced = GuiStack.CloseChild(child, pane, _menuWin, _rootWin, out string left);
            if (left != null) WarnOnce("ownleft:" + en.PluginName, $"{en.PluginName}: its own settings screen left ImGui calls open; closed for it ({left})");
            if (!balanced)
            {
                // it closed more windows than it opened: this menu's own windows are gone for this frame
                _ownGuiBroken.AddOrUpdate(inst, null);
                Warn($"{en.PluginName}: its own settings screen closed more ImGui windows than it opened; it is not called again for this instance");
            }
            if (GuiStack.At(pane)) ImGui.PopID();
        }
    }

    // Puts ImGui's stacks back after another mod's code drew something. Dear ImGui has a function for exactly this
    // (ErrorCheckEndWindowRecover, exported by the cimgui.dll of SharpPluginLoader 2.0.0), but ImGui.NET does not list it, so it
    // is looked up in the loaded cimgui.dll. When anything is not as expected (another ImGui version, a function that is missing)
    // the guard stays off: then only the exception is caught and the child region is closed the usual way.
    // Render thread only.
    internal static unsafe class GuiStack
    {
        private const string KnownVersion = "1.90.2";
        private const int FlagsOffset = 0x14;      // ImGuiWindow.Flags in that version
        private const int MaxWindows = 64;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern IntPtr GetModuleHandleW(string name);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void RecoverLog(IntPtr user, IntPtr format);   // printf-like in C; only the format text is read

        private static bool _looked, _usable;
        private static delegate* unmanaged[Cdecl]<IntPtr> _currentWindow;
        private static delegate* unmanaged[Cdecl]<IntPtr, IntPtr, void> _recover;
        private static readonly RecoverLog OnRecover = Recovered;       // kept alive for the native side
        private static IntPtr _onRecover;
        private static string _left;

        private static void Recovered(IntPtr user, IntPtr format)
        {
            try { _left ??= Marshal.PtrToStringUTF8(format) ?? ""; } catch { }
        }

        // looks the functions up once; false = the guard cannot be used
        public static bool Init(Action<string> log)
        {
            if (_looked) return _usable;
            _looked = true;
            try
            {
                IntPtr ctx = ImGui.GetCurrentContext();
                string version = ImGui.GetVersion() ?? "";
                IntPtr dll = GetModuleHandleW("cimgui.dll");
                if (ctx == IntPtr.Zero) log("ImGui guard off: no ImGui context");
                else if (!version.StartsWith(KnownVersion, StringComparison.Ordinal)) log($"ImGui guard off: ImGui {version}, not {KnownVersion}");
                else if (dll == IntPtr.Zero) log("ImGui guard off: cimgui.dll is not loaded");
                else if (!NativeLibrary.TryGetExport(dll, "igGetCurrentContext", out var context)
                         || !NativeLibrary.TryGetExport(dll, "igGetCurrentWindowRead", out var window)
                         || !NativeLibrary.TryGetExport(dll, "igErrorCheckEndWindowRecover", out var recover)) log("ImGui guard off: a function is missing in cimgui.dll");
                else if (((delegate* unmanaged[Cdecl]<IntPtr>)context)() != ctx) log("ImGui guard off: this cimgui.dll is not the one in use");
                else
                {
                    _currentWindow = (delegate* unmanaged[Cdecl]<IntPtr>)window;
                    _recover = (delegate* unmanaged[Cdecl]<IntPtr, IntPtr, void>)recover;
                    _onRecover = Marshal.GetFunctionPointerForDelegate(OnRecover);
                    _usable = true;
                    log($"ImGui guard on (ImGui {version})");
                }
            }
            catch (Exception e) { _usable = false; log($"ImGui guard off: {e.GetType().Name}"); }
            return _usable;
        }

        // the window that is drawn into now (0 = the guard is off)
        public static IntPtr Window => _usable ? _currentWindow() : IntPtr.Zero;

        // whether that window is still (or again) the current one; always true while the guard is off
        public static bool At(IntPtr window) => !_usable || window == IntPtr.Zero || _currentWindow() == window;

        // After an error in this menu's own drawing: closes everything that is still open inside this window. False when the window
        // is not open any more (then nothing may be closed). With the guard off nothing is done.
        public static bool BackTo(IntPtr window, IntPtr outer)
        {
            if (!_usable || window == IntPtr.Zero) return true;
            for (int i = 0; i < MaxWindows; i++)
            {
                IntPtr w = _currentWindow();
                if (w == window) { _recover(_onRecover, IntPtr.Zero); return true; }
                if (w == IntPtr.Zero || w == outer) return false;
                _recover(_onRecover, IntPtr.Zero);
                if (IsChild(w)) ImGui.EndChild(); else ImGui.End();
                if (_currentWindow() == w) return false;
            }
            return false;
        }

        private static bool IsChild(IntPtr window) =>
            (*(uint*)(window + FlagsOffset) & (uint)ImGuiWindowFlags.ChildWindow) != 0;

        // Closes everything that was left open inside the child region (windows, child regions and popups from the innermost
        // out, and in each of them its tables, tabs, trees, groups, ids, colors, styles and fonts), then the region itself. The three
        // windows around it are never closed here. left = the first thing that was still open (null = nothing). Returns false
        // when the region is already gone, that is when more was closed than opened.
        public static bool CloseChild(IntPtr child, IntPtr outer1, IntPtr outer2, IntPtr outer3, out string left)
        {
            left = null;
            if (!_usable || child == IntPtr.Zero || !IsChild(child)) { ImGui.EndChild(); return true; }
            _left = null;
            for (int i = 0; i < MaxWindows; i++)
            {
                IntPtr w = _currentWindow();
                if (w == child)
                {
                    _recover(_onRecover, IntPtr.Zero);
                    ImGui.EndChild();
                    left = _left;
                    return true;
                }
                if (w == IntPtr.Zero || w == outer1 || w == outer2 || w == outer3) break;
                _left ??= "a window or child region without its End";
                _recover(_onRecover, IntPtr.Zero);
                if (IsChild(w)) ImGui.EndChild(); else ImGui.End();
                if (_currentWindow() == w) break;   // ImGui did not close it
            }
            left = _left;
            return false;
        }
    }
}
