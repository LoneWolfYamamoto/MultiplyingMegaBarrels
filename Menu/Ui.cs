// The building blocks of the window: a box, a slider, a choice, a folded part and the small (?) with a text on hover.
// The menu draws its rows with them. The mods that draw a settings screen of their own use them too, so that all screens look the
// same. Everything here may be called only while ImGui draws.
//
// Rules for the texts: one short label per row and no brackets in it; the details go into the help text, one or two short sentences.
#nullable disable
using System;
using System.Numerics;
using ImGuiNET;

namespace EmbeddedModMenu
{
    internal static class Ui
    {
        public static readonly Vector4 Grey = new(0.66f, 0.68f, 0.72f, 1f);
        public static readonly Vector4 Orange = new(1f, 0.72f, 0.3f, 1f);
        public static readonly Vector4 Red = new(1f, 0.45f, 0.45f, 1f);
        public static readonly Vector4 Green = new(0.35f, 0.85f, 0.4f, 1f);

        // True while a menu draws the settings screen of a mod inside its own window (also when the menu runs in another mod). The
        // menu shows the mod's title, one line about it, its on/off box and the language there: the mod leaves these out.
        public static bool InMenu => AppDomain.CurrentDomain.GetData(EmbeddedMenu.InMenuKey) is true;

        // words that every settings screen needs
        public static string Enabled(bool ja) => ja ? "入れる" : "Enabled";
        public static string Advanced(bool ja) => ja ? "くわしい設定" : "Advanced";
        public static string Default(bool ja, string value) => ja ? "初めは " + value : "default " + value;
        public static string LogLabel(bool ja) => ja ? "記録のファイルを書く" : "Write a log file";
        public static string LogHelp(bool ja) => ja ? "不具合を知らせるときに使います。" : "For reporting a problem.";
        public static string ResetLabel(bool ja) => ja ? "初めの設定に戻す" : "Reset to default";
        public static string ResetSure(bool ja) => ja ? "もう一度押すと戻ります" : "Click again to reset";

        // ---------- text ----------
        // wrapped at the right edge; '%' and '#' are shown as they are
        public static void Text(Vector4 color, string s)
        {
            if (string.IsNullOrEmpty(s)) return;
            ImGui.PushStyleColor(ImGuiCol.Text, color);
            ImGui.PushTextWrapPos(0f);
            try { ImGui.TextUnformatted(s); }
            finally { ImGui.PopTextWrapPos(); ImGui.PopStyleColor(); }
        }

        public static void Note(string s) => Text(Grey, s);
        public static void Warn(string s) => Text(Orange, s);

        // a small (?) behind the last item, with this text while the mouse is on it
        public static void Help(string s)
        {
            if (string.IsNullOrEmpty(s)) return;
            ImGui.SameLine(0f, ImGui.GetStyle().ItemInnerSpacing.X + 2f);
            ImGui.PushStyleColor(ImGuiCol.Text, Grey);
            try { ImGui.TextUnformatted("(?)"); }
            finally { ImGui.PopStyleColor(); }
            if (ImGui.IsItemHovered()) Tip(s);
        }

        public static void Tip(string s)
        {
            if (!ImGui.BeginTooltip()) return;
            try
            {
                ImGui.PushTextWrapPos(ImGui.GetFontSize() * 24f);
                try { ImGui.TextUnformatted(s); }
                finally { ImGui.PopTextWrapPos(); }
            }
            finally { ImGui.EndTooltip(); }
        }

        private static float HelpWidth(string help) =>
            string.IsNullOrEmpty(help) ? 0f : ImGui.GetStyle().ItemInnerSpacing.X + 2f + ImGui.CalcTextSize("(?)").X;

        // ---------- greyed out ----------
        // The loader's style draws disabled items like the others, so the grey is asked for here.
        public static void Lock(bool locked)
        {
            if (!locked) return;
            ImGui.PushStyleVar(ImGuiStyleVar.DisabledAlpha, 0.45f);
            ImGui.BeginDisabled();
        }

        public static void Unlock(bool locked)
        {
            if (!locked) return;
            ImGui.EndDisabled();
            ImGui.PopStyleVar();
        }

        // ---------- boxes ----------
        // The ids are used as "###id", so they stay the same in every language. All of these return true when the player clicked.
        public static bool Check(string id, string label, ref bool value, string help = null, bool usable = true)
        {
            bool clicked;
            Lock(!usable);
            try { clicked = ImGui.Checkbox(label + "###" + id, ref value); }
            finally { Unlock(!usable); }
            Help(help);
            return clicked;
        }

        // One box for several settings. state: true = all on, false = all off, null = they differ (a filled square; nothing is changed
        // until the player clicks, then all are switched on).
        public static bool CheckAll(string id, string label, bool? state, out bool now, string help = null, bool usable = true)
        {
            int flags = state == null ? 1 : state.Value ? 3 : 0;
            bool clicked;
            Lock(!usable);
            try { clicked = ImGui.CheckboxFlags(label + "###" + id, ref flags, 3); }
            finally { Unlock(!usable); }
            Help(help);
            now = flags == 3;
            return clicked;
        }

        // one of several choices
        public static bool Pick(string id, string label, bool picked, string help = null, bool usable = true)
        {
            bool clicked;
            Lock(!usable);
            try { clicked = ImGui.RadioButton(label + "###" + id, picked); }
            finally { Unlock(!usable); }
            Help(help);
            return clicked;
        }

        // the width of a box with this label
        public static float BoxWidth(string label, string help = null) =>
            ImGui.GetFrameHeight() + ImGui.GetStyle().ItemInnerSpacing.X + ImGui.CalcTextSize(label).X + HelpWidth(help);

        // the next item goes on the same line when this much width is still free there
        public static void SameLineIfFits(float width)
        {
            float right = ImGui.GetWindowPos().X + ImGui.GetWindowContentRegionMax().X;
            float gap = ImGui.GetStyle().ItemSpacing.X;
            if (ImGui.GetItemRectMax().X + gap + width <= right) ImGui.SameLine();
        }

        // ---------- sliders ----------
        // The label on the left, the slider in the middle, the normal value in grey on the right. In a narrow window the label has a line
        // of its own. format is a printf text, or plain text without a % code (then a real % is written as %%).
        public static bool Slider(string id, string label, ref float value, float min, float max, string format, string normal = null,
                                  string help = null, bool usable = true)
        {
            float font = ImGui.GetFontSize(), gap = ImGui.GetStyle().ItemSpacing.X, x0 = ImGui.GetCursorPosX();
            float width = ImGui.GetContentRegionAvail().X;
            float right = string.IsNullOrEmpty(normal) ? 0f : Math.Max(ImGui.CalcTextSize(normal).X, font * 5.5f) + gap;
            ImGui.AlignTextToFramePadding();
            Lock(!usable);
            try { ImGui.TextUnformatted(label); }
            finally { Unlock(!usable); }
            Help(help);
            float column = Math.Clamp(width * 0.36f, font * 9f, font * 13f);
            float used = ImGui.CalcTextSize(label).X + HelpWidth(help) + gap;
            if (Math.Max(column, used) + right + font * 6f <= width) ImGui.SameLine(x0 + Math.Max(column, used));
            float free = ImGui.GetContentRegionAvail().X - right;
            ImGui.SetNextItemWidth(Math.Max(font * 5f, Math.Min(free, font * 20f)));
            bool changed;
            Lock(!usable);
            try { changed = ImGui.SliderFloat("##" + id, ref value, min, max, format, ImGuiSliderFlags.AlwaysClamp); }
            finally { Unlock(!usable); }
            if (!string.IsNullOrEmpty(normal))
            {
                ImGui.SameLine();
                ImGui.PushStyleColor(ImGuiCol.Text, Grey);
                try { ImGui.TextUnformatted(normal); }
                finally { ImGui.PopStyleColor(); }
            }
            return changed && usable && float.IsFinite(value);
        }

        // ---------- parts of the screen ----------
        // a folded part (closed at first); its rows are drawn while this returns true
        public static bool Fold(string id, string label) => ImGui.CollapsingHeader(label + "###" + id);

        private static uint _resetId;
        private static double _resetUntil;

        // "Reset to default": true at the second click, so that one wrong click changes nothing
        public static bool Reset(bool ja) => Reset(ResetLabel(ja), ResetSure(ja));

        public static bool Reset(string label, string sure)
        {
            uint id = ImGui.GetID("###reset");
            bool ask = _resetId == id && ImGui.GetTime() < _resetUntil;
            // quieter than the other buttons: it is rarely wanted
            ImGui.PushStyleColor(ImGuiCol.Button, ImGui.GetColorU32(ImGuiCol.FrameBg));
            ImGui.PushStyleColor(ImGuiCol.Text, ask ? Orange : Grey);
            bool clicked;
            try { clicked = ImGui.Button((ask ? sure : label) + "###reset"); }
            finally { ImGui.PopStyleColor(2); }
            if (!clicked) return false;
            _resetId = ask ? 0 : id;
            _resetUntil = ImGui.GetTime() + 4.0;
            return ask;
        }
    }
}
