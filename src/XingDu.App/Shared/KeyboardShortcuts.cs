using System.Windows.Input;

namespace XingDu.Shared;

[Flags]
public enum ShortcutModifiers
{
    None = 0,
    Ctrl = 1,
    Alt = 2,
    Shift = 4,
    Win = 8
}

/// <summary>规范化快捷键组合（修饰键 + 主键），用于设置页展示、录制匹配与持久化字符串。</summary>
public sealed class KeyChord
{
    public ShortcutModifiers Modifiers { get; init; }
    public int VirtualKey { get; init; }
    public string KeyToken { get; init; } = "";
    public bool IsEmpty => VirtualKey == 0 || string.IsNullOrEmpty(KeyToken);

    public string Canonical => Format(Modifiers, KeyToken);
    public string[] DisplayParts => string.IsNullOrEmpty(Canonical)
        ? Array.Empty<string>()
        : Canonical.Split('+', StringSplitOptions.RemoveEmptyEntries);

    public static string Format(ShortcutModifiers mods, string keyToken)
    {
        if (string.IsNullOrEmpty(keyToken)) return "";
        var parts = new List<string>(5);
        if ((mods & ShortcutModifiers.Ctrl) != 0) parts.Add("Ctrl");
        if ((mods & ShortcutModifiers.Alt) != 0) parts.Add("Alt");
        if ((mods & ShortcutModifiers.Shift) != 0) parts.Add("Shift");
        if ((mods & ShortcutModifiers.Win) != 0) parts.Add("Win");
        parts.Add(keyToken);
        return string.Join("+", parts);
    }

    public static ShortcutModifiers FromWpfModifiers(ModifierKeys mods)
    {
        ShortcutModifiers result = ShortcutModifiers.None;
        if ((mods & ModifierKeys.Control) != 0) result |= ShortcutModifiers.Ctrl;
        if ((mods & ModifierKeys.Alt) != 0) result |= ShortcutModifiers.Alt;
        if ((mods & ModifierKeys.Shift) != 0) result |= ShortcutModifiers.Shift;
        if ((mods & ModifierKeys.Windows) != 0) result |= ShortcutModifiers.Win;
        return result;
    }

    public static bool TryParse(string? text, out KeyChord chord)
    {
        chord = new KeyChord();
        if (string.IsNullOrWhiteSpace(text)) return false;
        string[] parts = text.Trim().Split('+', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return false;
        ShortcutModifiers mods = ShortcutModifiers.None;
        for (int i = 0; i < parts.Length - 1; i++)
        {
            if (string.Equals(parts[i], "Ctrl", StringComparison.OrdinalIgnoreCase)) mods |= ShortcutModifiers.Ctrl;
            else if (string.Equals(parts[i], "Alt", StringComparison.OrdinalIgnoreCase)) mods |= ShortcutModifiers.Alt;
            else if (string.Equals(parts[i], "Shift", StringComparison.OrdinalIgnoreCase)) mods |= ShortcutModifiers.Shift;
            else if (string.Equals(parts[i], "Win", StringComparison.OrdinalIgnoreCase)) mods |= ShortcutModifiers.Win;
            else return false;
        }
        string token = NormalizeToken(parts[^1]);
        if (!TryTokenToVk(token, out int vk)) return false;
        chord = new KeyChord { Modifiers = mods, VirtualKey = vk, KeyToken = token };
        return true;
    }

    public static bool TryCapture(Key key, ModifierKeys modifiers, out KeyChord chord, out string errorKey)
    {
        chord = new KeyChord();
        errorKey = KeyShortcutErrors.Unsupported;
        if (IsModifierKey(key)) return false;
        if (!TryMapKey(key, out string token, out int vk)) return false;

        ShortcutModifiers mods = FromWpfModifiers(modifiers);
        bool standaloneAllowed = token.Length >= 2 && token[0] == 'F' &&
                                 int.TryParse(token[1..], out int fnum) && fnum is >= 1 and <= 12;
        if (mods == ShortcutModifiers.None && !standaloneAllowed)
            return false;
        if (IsReserved(mods, vk, token))
            return false;

        chord = new KeyChord { Modifiers = mods, VirtualKey = vk, KeyToken = token };
        errorKey = "";
        return true;
    }

    public bool Matches(int vk, ShortcutModifiers mods)
        => !IsEmpty && VirtualKey == vk && Modifiers == mods;

    private static bool IsModifierKey(Key key) => key is
        Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or
        Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin or
        Key.System;

    private static bool IsReserved(ShortcutModifiers mods, int vk, string token)
    {
        // 系统保留组合（按 UU 规则不可设置）
        if (mods == ShortcutModifiers.Win && token is "L" or "D" or "R" or "E" or "S" or "Tab")
            return true;
        if (mods == (ShortcutModifiers.Ctrl | ShortcutModifiers.Alt) && vk == 0x2E /* Delete */)
            return true;
        if (mods == (ShortcutModifiers.Ctrl | ShortcutModifiers.Shift) && vk == 0x1B /* Esc */)
            return true;
        if (mods == ShortcutModifiers.Alt && vk == 0x73 /* F4 */)
            return true;
        return false;
    }

    private static bool TryMapKey(Key key, out string token, out int vk)
    {
        token = "";
        vk = KeyInterop.VirtualKeyFromKey(key);
        if (key is >= Key.A and <= Key.Z)
        {
            token = ((char)('A' + (key - Key.A))).ToString();
            vk = 0x41 + (key - Key.A);
            return true;
        }
        if (key is >= Key.D0 and <= Key.D9)
        {
            token = ((char)('0' + (key - Key.D0))).ToString();
            vk = 0x30 + (key - Key.D0);
            return true;
        }
        if (key is >= Key.F1 and <= Key.F12)
        {
            int n = key - Key.F1 + 1;
            token = "F" + n;
            vk = 0x70 + n - 1;
            return true;
        }
        switch (key)
        {
            case Key.Return: token = "Enter"; vk = 0x0D; return true;
            case Key.Escape: token = "Esc"; vk = 0x1B; return true;
            case Key.Tab: token = "Tab"; vk = 0x09; return true;
            case Key.Space: token = "Space"; vk = 0x20; return true;
            case Key.Back: token = "Backspace"; vk = 0x08; return true;
            case Key.Delete: token = "Delete"; vk = 0x2E; return true;
            case Key.Insert: token = "Insert"; vk = 0x2D; return true;
            case Key.Home: token = "Home"; vk = 0x24; return true;
            case Key.End: token = "End"; vk = 0x23; return true;
            case Key.PageUp: token = "PgUp"; vk = 0x21; return true;
            case Key.PageDown: token = "PgDn"; vk = 0x22; return true;
            case Key.Left: token = "←"; vk = 0x25; return true;
            case Key.Up: token = "↑"; vk = 0x26; return true;
            case Key.Right: token = "→"; vk = 0x27; return true;
            case Key.Down: token = "↓"; vk = 0x28; return true;
            case Key.OemPlus: token = "="; vk = 0xBB; return true;
            case Key.OemMinus: token = "-"; vk = 0xBD; return true;
            case Key.OemOpenBrackets: token = "["; vk = 0xDB; return true;
            case Key.OemCloseBrackets: token = "]"; vk = 0xDD; return true;
            case Key.OemPipe: token = "\\"; vk = 0xDC; return true;
            case Key.OemSemicolon: token = ";"; vk = 0xBA; return true;
            case Key.OemQuotes: token = "'"; vk = 0xDE; return true;
            case Key.OemComma: token = ","; vk = 0xBC; return true;
            case Key.OemPeriod: token = "."; vk = 0xBE; return true;
            case Key.OemQuestion: token = "/"; vk = 0xBF; return true;
            case Key.OemTilde: token = "`"; vk = 0xC0; return true;
            case Key.PrintScreen: token = "PrtSc"; vk = 0x2C; return true;
            case Key.Pause: token = "Pause"; vk = 0x13; return true;
            case Key.CapsLock: token = "Caps"; vk = 0x14; return true;
            default:
                return false;
        }
    }

    private static string NormalizeToken(string token)
    {
        if (token.Length == 1)
        {
            char c = char.ToUpperInvariant(token[0]);
            return c.ToString();
        }
        return token.ToLowerInvariant() switch
        {
            "enter" => "Enter",
            "esc" => "Esc",
            "tab" => "Tab",
            "space" => "Space",
            "backspace" => "Backspace",
            "delete" => "Delete",
            "insert" => "Insert",
            "home" => "Home",
            "end" => "End",
            "pgup" => "PgUp",
            "pgdn" => "PgDn",
            "prtsc" => "PrtSc",
            "pause" => "Pause",
            "caps" => "Caps",
            _ => token
        };
    }

    private static bool TryTokenToVk(string token, out int vk)
    {
        vk = 0;
        if (token.Length == 1)
        {
            char c = char.ToUpperInvariant(token[0]);
            if (c is >= 'A' and <= 'Z') { vk = 0x41 + (c - 'A'); return true; }
            if (c is >= '0' and <= '9') { vk = 0x30 + (c - '0'); return true; }
            switch (c)
            {
                case '=': vk = 0xBB; return true;
                case '-': vk = 0xBD; return true;
                case '[': vk = 0xDB; return true;
                case ']': vk = 0xDD; return true;
                case '\\': vk = 0xDC; return true;
                case ';': vk = 0xBA; return true;
                case '\'': vk = 0xDE; return true;
                case ',': vk = 0xBC; return true;
                case '.': vk = 0xBE; return true;
                case '/': vk = 0xBF; return true;
                case '`': vk = 0xC0; return true;
            }
        }
        if (token.Length >= 2 && token[0] == 'F' && int.TryParse(token[1..], out int fnum) && fnum is >= 1 and <= 12)
        {
            vk = 0x70 + fnum - 1;
            return true;
        }
        switch (token.ToLowerInvariant())
        {
            case "enter": vk = 0x0D; return true;
            case "esc": vk = 0x1B; return true;
            case "tab": vk = 0x09; return true;
            case "space": vk = 0x20; return true;
            case "backspace": vk = 0x08; return true;
            case "delete": vk = 0x2E; return true;
            case "insert": vk = 0x2D; return true;
            case "home": vk = 0x24; return true;
            case "end": vk = 0x23; return true;
            case "pgup": vk = 0x21; return true;
            case "pgdn": vk = 0x22; return true;
            case "←": vk = 0x25; return true;
            case "↑": vk = 0x26; return true;
            case "→": vk = 0x27; return true;
            case "↓": vk = 0x28; return true;
            case "prtsc": vk = 0x2C; return true;
            case "pause": vk = 0x13; return true;
            case "caps": vk = 0x14; return true;
            default: return false;
        }
    }
}

public static class KeyShortcutErrors
{
    public const string Unsupported = "kbd.err_unsupported";
    public const string Exists = "kbd.err_exists";
}

/// <summary>功能快捷键目录（按 UU 远程 Windows 4.49 设置-键盘实机核对：18 项）。</summary>
public static class FunctionShortcutCatalog
{
    public const string RemoteMouse = "remote_mouse";
    public const string ExitPrivacy = "exit_privacy";
    public const string PrevScreen = "prev_screen";
    public const string NextScreen = "next_screen";
    public const string Fullscreen = "fullscreen";
    public const string FloatingBall = "floating_ball";
    public const string ToggleMute = "toggle_mute";
    public const string BossKey = "boss_key";
    public const string SendCtrlAltDel = "send_ctrl_alt_del";
    public const string FileTransfer = "file_transfer";
    public const string TogglePrivacySaver = "toggle_privacy_saver";
    public const string ExitRemote = "exit_remote";
    public const string SwitchWindow = "switch_window";
    public const string NetworkStatus = "network_status";
    public const string MiniWindow = "mini_window";
    public const string ViewMode = "view_mode";
    public const string Toolbar = "toggle_toolbar";
    public const string Annotation = "toggle_annotation";

    public sealed record Definition(string ActionId, string TitleKey, string DefaultChord);

    public static readonly IReadOnlyList<Definition> All = new List<Definition>
    {
        new(RemoteMouse, "kbd.fn.remote_mouse", "Ctrl+Alt+Enter"),
        new(ExitPrivacy, "kbd.fn.exit_privacy", "Ctrl+Alt+P"),
        new(PrevScreen, "kbd.fn.prev_screen", "Ctrl+Alt+←"),
        new(NextScreen, "kbd.fn.next_screen", "Ctrl+Alt+→"),
        new(Fullscreen, "kbd.fn.fullscreen", "Ctrl+Alt+F"),
        new(FloatingBall, "kbd.fn.floating_ball", "Ctrl+Alt+G"),
        new(ToggleMute, "kbd.fn.toggle_mute", ""),
        new(BossKey, "kbd.fn.boss_key", ""),
        new(SendCtrlAltDel, "kbd.fn.send_cad", ""),
        new(FileTransfer, "kbd.fn.file_transfer", ""),
        new(TogglePrivacySaver, "kbd.fn.privacy_saver", ""),
        new(ExitRemote, "kbd.fn.exit_remote", ""),
        new(SwitchWindow, "kbd.fn.switch_window", ""),
        new(NetworkStatus, "kbd.fn.network_status", ""),
        new(MiniWindow, "kbd.fn.mini_window", "Ctrl+Alt+U"),
        new(ViewMode, "kbd.fn.view_mode", "Alt+Shift+V"),
        new(Toolbar, "kbd.fn.toolbar", "Ctrl+\\"),
        new(Annotation, "kbd.fn.annotation", "Alt+Shift+D")
    };

    public static string GetDefaultChord(string actionId)
    {
        foreach (var def in All)
            if (def.ActionId == actionId) return def.DefaultChord;
        return "";
    }

    public static string GetTitleKey(string actionId)
    {
        foreach (var def in All)
            if (def.ActionId == actionId) return def.TitleKey;
        return actionId;
    }
}

/// <summary>快捷键配置中心：仅控制端响应列表 + 功能快捷键（含默认值/冲突校验/持久化覆盖）。</summary>
public sealed class KeyboardShortcutManager
{
    private readonly List<string> _controller = new();
    private readonly Dictionary<string, string> _functionOverrides = new(StringComparer.Ordinal);

    public event Action? Changed;

    public IReadOnlyList<string> ControllerShortcuts => _controller;

    public void Load(Dictionary<string, string>? functionOverrides, List<string>? controllerShortcuts)
    {
        _functionOverrides.Clear();
        _controller.Clear();
        if (functionOverrides != null)
        {
            foreach (var kv in functionOverrides)
                if (!string.IsNullOrEmpty(kv.Key) && kv.Value != null)
                    _functionOverrides[kv.Key] = kv.Value;
        }
        if (controllerShortcuts != null)
        {
            foreach (var chord in controllerShortcuts)
                if (!string.IsNullOrWhiteSpace(chord)) _controller.Add(chord.Trim());
        }
    }

    public Dictionary<string, string> ExportFunctionOverrides() => new(_functionOverrides, StringComparer.Ordinal);
    public List<string> ExportControllerShortcuts() => new(_controller);

    public string GetFunctionChord(string actionId)
        => _functionOverrides.TryGetValue(actionId, out var chord)
            ? chord
            : FunctionShortcutCatalog.GetDefaultChord(actionId);

    public string GetDefaultChord(string actionId) => FunctionShortcutCatalog.GetDefaultChord(actionId);

    public bool IsDefaultFunctionChord(string actionId)
        => !_functionOverrides.ContainsKey(actionId) ||
           string.Equals(_functionOverrides[actionId], FunctionShortcutCatalog.GetDefaultChord(actionId), StringComparison.Ordinal);

    public bool TryGetFunctionChord(string actionId, out KeyChord chord, out string chordText)
    {
        chordText = GetFunctionChord(actionId);
        return KeyChord.TryParse(chordText, out chord);
    }

    public string? ValidateChordText(string? chordText, out string canonical)
    {
        canonical = "";
        if (string.IsNullOrWhiteSpace(chordText)) return null;
        if (!KeyChord.TryParse(chordText, out var parsed)) return KeyShortcutErrors.Unsupported;
        canonical = parsed.Canonical;
        if (parsed.Modifiers == ShortcutModifiers.None && !(parsed.KeyToken.Length >= 2 && parsed.KeyToken[0] == 'F' &&
                int.TryParse(parsed.KeyToken[1..], out int fnum) && fnum is >= 1 and <= 12))
            return KeyShortcutErrors.Unsupported;
        return null;
    }

    public string? FindConflict(string chord, string? ignoreActionId = null, int? ignoreControllerIndex = null)
    {
        if (string.IsNullOrEmpty(chord)) return null;
        foreach (var def in FunctionShortcutCatalog.All)
        {
            if (def.ActionId == ignoreActionId) continue;
            string existing = GetFunctionChord(def.ActionId);
            if (!string.IsNullOrEmpty(existing) && string.Equals(existing, chord, StringComparison.OrdinalIgnoreCase))
                return KeyShortcutErrors.Exists;
        }
        for (int i = 0; i < _controller.Count; i++)
        {
            if (ignoreControllerIndex.HasValue && ignoreControllerIndex.Value == i) continue;
            if (string.Equals(_controller[i], chord, StringComparison.OrdinalIgnoreCase))
                return KeyShortcutErrors.Exists;
        }
        return null;
    }

    public bool TrySetFunctionChord(string actionId, string? chordText, out string errorKey)
    {
        errorKey = "";
        string chord = (chordText ?? "").Trim();
        if (chord.Length > 0)
        {
            if (!KeyChord.TryParse(chord, out var parsed))
            {
                errorKey = KeyShortcutErrors.Unsupported;
                return false;
            }
            chord = parsed.Canonical;
            string? conflict = FindConflict(chord, ignoreActionId: actionId);
            if (conflict != null)
            {
                errorKey = conflict;
                return false;
            }
        }
        string defaultChord = GetDefaultChord(actionId);
        if (string.Equals(chord, defaultChord, StringComparison.OrdinalIgnoreCase))
            _functionOverrides.Remove(actionId);
        else
            _functionOverrides[actionId] = chord;
        Changed?.Invoke();
        return true;
    }

    public void ResetFunctionChord(string actionId)
    {
        _functionOverrides.Remove(actionId);
        Changed?.Invoke();
    }

    public void ResetAllFunctionShortcuts()
    {
        _functionOverrides.Clear();
        Changed?.Invoke();
    }

    public bool TryAddControllerChord(string? chordText, out string errorKey)
    {
        errorKey = "";
        string chord = (chordText ?? "").Trim();
        if (chord.Length == 0) { errorKey = KeyShortcutErrors.Unsupported; return false; }
        if (!KeyChord.TryParse(chord, out var parsed)) { errorKey = KeyShortcutErrors.Unsupported; return false; }
        chord = parsed.Canonical;
        string? conflict = FindConflict(chord);
        if (conflict != null) { errorKey = conflict; return false; }
        _controller.Add(chord);
        Changed?.Invoke();
        return true;
    }

    public bool TryUpdateControllerChord(int index, string? chordText, out string errorKey)
    {
        errorKey = "";
        if (index < 0 || index >= _controller.Count) { errorKey = KeyShortcutErrors.Unsupported; return false; }
        string chord = (chordText ?? "").Trim();
        if (chord.Length == 0) { errorKey = KeyShortcutErrors.Unsupported; return false; }
        if (!KeyChord.TryParse(chord, out var parsed)) { errorKey = KeyShortcutErrors.Unsupported; return false; }
        chord = parsed.Canonical;
        string? conflict = FindConflict(chord, ignoreControllerIndex: index);
        if (conflict != null) { errorKey = conflict; return false; }
        _controller[index] = chord;
        Changed?.Invoke();
        return true;
    }

    public void RemoveControllerChord(int index)
    {
        if (index < 0 || index >= _controller.Count) return;
        _controller.RemoveAt(index);
        Changed?.Invoke();
    }

    public string? MatchFunctionShortcut(int vk, ShortcutModifiers mods)
    {
        if (vk == 0) return null;
        foreach (var def in FunctionShortcutCatalog.All)
        {
            string chordText = GetFunctionChord(def.ActionId);
            if (chordText.Length == 0) continue;
            if (KeyChord.TryParse(chordText, out var chord) && chord.Matches(vk, mods))
                return def.ActionId;
        }
        return null;
    }

    public bool IsControllerOnlyShortcut(int vk, ShortcutModifiers mods)
    {
        if (vk == 0) return false;
        foreach (var chordText in _controller)
        {
            if (KeyChord.TryParse(chordText, out var chord) && chord.Matches(vk, mods))
                return true;
        }
        return false;
    }
}
