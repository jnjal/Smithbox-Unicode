using System;
using System.Collections.Generic;
using System.Numerics;
using System.Text;
using Hexa.NET.ImGui;

namespace StudioCore.Editors.TextEditor;

/// <summary>
/// A multiline text box that can show and edit Arabic-script text.
///
/// ImGui's InputText draws codepoints left to right with no shaping, so Persian text there reads
/// as isolated letters in reverse order, and that cannot be fixed from outside the widget. This
/// one keeps the logical string as its text (so what is written to the FMG never changes) and does
/// its own layout: each line is shaped by TextShaper into visual order, then wrapped and drawn with
/// the window draw list. The caret, the selection, mouse picking and the arrow keys all translate
/// between the logical text and that visual layout.
///
/// Only what the text editor needs is implemented: typing, Backspace/Delete, Enter, arrows,
/// Home/End, selection with the mouse or Shift, copy/cut/paste and a small undo stack.
/// </summary>
public static class RtlTextInput
{
    /// <summary>
    /// Draws the box and returns true when the text changed this frame. The caller commits on
    /// <see cref="Deactivated"/>, which fires on the frame the box is left after an edit.
    /// </summary>
    public static bool Draw(string id, ref string text, Vector2 size)
    {
        var state = GetState(id);
        var requested = state.PendingCommit;

        state.PendingCommit = false;
        state.Deactivated = false;
        state.Hovered = false;
        state.Changed = false;
        state.LastDrawFrame = ImGui.GetFrameCount();

        var incoming = text ?? "";

        // Another entry was selected: adopt its text while the box isn't in use
        if (!state.Active && !requested && state.Text != incoming)
        {
            state.Text = incoming;
            state.Cursor = Math.Min(state.Cursor, state.Text.Length);
            state.Anchor = Math.Min(state.Anchor, state.Text.Length);
        }

        var width = size.X > 0 ? size.X : ImGui.GetContentRegionAvail().X;

        ImGui.BeginChild($"##{id}", new Vector2(width, size.Y), ImGuiChildFlags.Borders);

        state.Hovered = ImGui.IsWindowHovered();

        DrawContents(state);

        ImGui.EndChild();

        // Hand our text back when it changed, and also when the box was left by a Save
        if (state.Changed || requested)
            text = state.Text;

        if (requested)
            state.Deactivated = true;

        return state.Changed;
    }

    /// <summary>True on the frame the box is left after an edit; the caller commits then.</summary>
    public static bool Deactivated(string id)
    {
        var state = GetState(id);

        if (!state.Deactivated)
            return false;

        state.Deactivated = false;

        return true;
    }

    /// <summary>Whether the mouse is over the box, for tooltips.</summary>
    public static bool IsHovered(string id)
    {
        return GetState(id).Hovered;
    }

    /// <summary>Whether any box is being edited, so editor shortcuts leave the keys to it.</summary>
    public static bool AnyActive
    {
        get
        {
            var frame = ImGui.GetFrameCount();

            foreach (var state in States.Values)
            {
                if (state.Active && frame - state.LastDrawFrame <= 2)
                    return true;
            }

            return false;
        }
    }

    /// <summary>
    /// Leaves the box being edited without a mouse click (the Save keybind), so its edit is
    /// committed by the frame that follows.
    /// </summary>
    public static void DeactivateAll()
    {
        foreach (var state in States.Values)
        {
            if (!state.Active)
                continue;

            state.Active = false;
            state.Dragging = false;
            state.PendingCommit = true;
        }
    }

    #region State

    private sealed class State
    {
        public string Text = "";
        public string Original = "";
        public int Cursor;
        public int Anchor;
        public bool Active;
        public bool Hovered;
        public bool Changed;
        public bool Deactivated;
        public bool PendingCommit;
        public int LastDrawFrame;
        public bool Dragging;
        public double CaretTime;
        public readonly List<(string Text, int Cursor, int Anchor)> Undo = new();
        public readonly List<(string Text, int Cursor, int Anchor)> Redo = new();
    }

    private static readonly Dictionary<string, State> States = new();

    private static State GetState(string id)
    {
        if (!States.TryGetValue(id, out var state))
        {
            state = new State();
            States[id] = state;
        }

        return state;
    }

    #endregion

    #region Layout

    private sealed class LineInfo
    {
        public int Start;          // index of the line's first character in the whole text
        public string Source;      // the line as stored, logical order
        public string Visual;      // shaped and reordered for drawing
        public int[] Map;          // visual index -> index within Source
        public bool Rtl;
    }

    private sealed class Row
    {
        public LineInfo Line;
        public int VisStart;       // first visual character on this row (index within Line.Visual)
        public int VisEnd;         // one past the last
        public float X;            // left of the drawn text, within the content region
        public float Top;
    }

    private sealed class Layout
    {
        /// <summary>Rows in drawing order, top to bottom.</summary>
        public readonly List<Row> Rows = new();
        public readonly List<LineInfo> Lines = new();
        public float LineHeight;

        public int LineAt(int index)
        {
            for (int i = Lines.Count - 1; i >= 0; i--)
            {
                if (index >= Lines[i].Start)
                    return i;
            }

            return 0;
        }

        /// <summary>Where a logical caret position sits in the visual order of its line.</summary>
        public int VisualIndexForLogical(LineInfo line, int local)
        {
            if (!line.Rtl)
                return Math.Clamp(local, 0, line.Visual.Length);

            // The caret is left of every visual character whose logical index is after it
            var count = 0;

            for (int v = 0; v < line.Map.Length; v++)
            {
                if (line.Map[v] >= local)
                    count++;
            }

            return count;
        }

        /// <summary>The logical caret position of a visual position within its line.</summary>
        public int LogicalIndexForVisual(LineInfo line, int visual)
        {
            if (!line.Rtl)
                return Math.Clamp(visual, 0, line.Source.Length);

            if (visual >= line.Map.Length)
                return 0;

            var max = -1;

            for (int v = visual; v < line.Map.Length; v++)
            {
                if (line.Map[v] > max)
                    max = line.Map[v];
            }

            return Math.Clamp(max + 1, 0, line.Source.Length);
        }

        /// <summary>The row of the line that holds the given visual position.</summary>
        public Row RowForVisual(LineInfo line, int visual)
        {
            Row last = null;

            foreach (var row in Rows)
            {
                if (row.Line != line)
                    continue;

                if (row.VisStart <= visual && visual < row.VisEnd)
                    return row;

                if (row.VisEnd == line.Visual.Length && row.VisEnd > row.VisStart)
                {
                    if (visual >= row.VisEnd)
                        last = row;
                }
            }

            // The caret at the very end of the line belongs to the last row of that line
            if (last != null)
                return last;

            foreach (var row in Rows)
            {
                if (row.Line == line)
                    last = row;
            }

            return last;
        }
    }

    private static Layout BuildLayout(string text, float width)
    {
        var layout = new Layout
        {
            LineHeight = ImGui.GetTextLineHeight(),
        };

        var start = 0;

        while (true)
        {
            var end = text.IndexOf('\n', start);

            var line = new LineInfo
            {
                Start = start,
                Source = end < 0 ? text[start..] : text[start..end],
            };

            line.Visual = TextShaper.ShapeLineWithMap(line.Source, out var map);
            line.Map = map;
            line.Rtl = TextShaper.ContainsRtl(line.Source);

            layout.Lines.Add(line);

            if (end < 0)
                break;

            start = end + 1;
        }

        var top = 0f;

        foreach (var line in layout.Lines)
        {
            top = WrapLine(layout, line, width, top);
        }

        return layout;
    }

    /// <summary>
    /// Split one logical line into the rows it needs, and return the top of the next line.
    /// A right-to-left line starts at the right, so its rows are cut from the end of the visual
    /// string: reading top to bottom is reading the text.
    /// </summary>
    private static float WrapLine(Layout layout, LineInfo line, float width, float top)
    {
        var visual = line.Visual;
        var chunks = new List<(int Start, int End)>();

        if (!line.Rtl)
        {
            var start = 0;

            while (start < visual.Length)
            {
                var end = start;
                var rowWidth = 0f;
                var lastSpace = -1;

                while (end < visual.Length)
                {
                    var charWidth = CharWidth(visual[end]);

                    if (end > start && rowWidth + charWidth > width)
                        break;

                    rowWidth += charWidth;

                    if (visual[end] == ' ')
                        lastSpace = end;

                    end++;
                }

                if (end < visual.Length && lastSpace >= start)
                    end = lastSpace + 1;

                if (end <= start)
                    end = start + 1;

                chunks.Add((start, end));
                start = end;
            }
        }
        else
        {
            var end = visual.Length;

            while (end > 0)
            {
                var start = end;
                var rowWidth = 0f;
                var lastSpace = -1;

                while (start > 0)
                {
                    var charWidth = CharWidth(visual[start - 1]);

                    if (start < end && rowWidth + charWidth > width)
                        break;

                    rowWidth += charWidth;
                    start--;

                    if (visual[start] == ' ')
                        lastSpace = start;
                }

                if (start > 0 && lastSpace >= start)
                    start = lastSpace;

                if (start >= end)
                    start = end - 1;

                chunks.Add((start, end));
                end = start;
            }
        }

        if (chunks.Count == 0)
            chunks.Add((0, 0));

        // Right-to-left chunks were collected from the end of the visual string, which is already
        // the drawing order (the text starts at the top right); left-to-right ones were collected
        // from the start.
        foreach (var (start, end) in chunks)
        {
            var rowWidth = 0f;

            for (int v = start; v < end; v++)
            {
                rowWidth += CharWidth(visual[v]);
            }

            layout.Rows.Add(new Row
            {
                Line = line,
                VisStart = start,
                VisEnd = end,
                X = line.Rtl ? Math.Max(0f, width - rowWidth) : 0f,
                Top = top,
            });

            top += layout.LineHeight;
        }

        return top;
    }

    private static readonly Dictionary<char, float> WidthCache = new();
    private static float _widthFontSize = -1f;

    private static float CharWidth(char c)
    {
        var size = ImGui.GetFontSize();

        if (size != _widthFontSize)
        {
            WidthCache.Clear();
            _widthFontSize = size;
        }

        if (WidthCache.TryGetValue(c, out var width))
            return width;

        width = c == '\r' ? 0f : ImGui.CalcTextSize(c.ToString()).X;
        WidthCache[c] = width;

        return width;
    }

    private static float WidthRange(LineInfo line, int from, int to)
    {
        var width = 0f;

        for (int v = from; v < to && v < line.Visual.Length; v++)
        {
            width += CharWidth(line.Visual[v]);
        }

        return width;
    }

    private static float CaretX(Layout layout, Row row, int visual)
    {
        var clamped = Math.Clamp(visual, row.VisStart, row.VisEnd);

        return row.X + WidthRange(row.Line, row.VisStart, clamped);
    }

    #endregion

    #region Drawing

    private static void DrawContents(State state)
    {
        var width = Math.Max(40f, ImGui.GetContentRegionAvail().X);
        var viewHeight = Math.Max(1f, ImGui.GetContentRegionAvail().Y);
        var layout = BuildLayout(state.Text, width);

        var caret = Math.Clamp(state.Cursor, 0, state.Text.Length);
        var lineIndex = layout.LineAt(caret);
        var line = layout.Lines[lineIndex];
        var local = caret - line.Start;
        var caretVisual = layout.VisualIndexForLogical(line, local);
        var caretRow = layout.RowForVisual(line, caretVisual);
        var caretX = CaretX(layout, caretRow, caretVisual);

        // Keep the caret in view
        var scrollY = ImGui.GetScrollY();
        var caretTop = caretRow.Top;
        var caretBottom = caretTop + layout.LineHeight;

        if (caretTop < scrollY)
            ImGui.SetScrollY(caretTop);
        else if (caretBottom > scrollY + viewHeight - 4f)
            ImGui.SetScrollY(caretBottom - viewHeight + 8f);

        // Reserve the content so the scrollbar appears
        var contentHeight = layout.Rows[^1].Top + layout.LineHeight;
        ImGui.Dummy(new Vector2(1f, contentHeight + 4f));

        var draw = ImGui.GetWindowDrawList();
        var pad = ImGui.GetStyle().WindowPadding;
        var origin = ImGui.GetWindowPos() + new Vector2(pad.X, pad.Y - ImGui.GetScrollY());
        var textColor = ImGui.GetColorU32(ImGuiCol.Text);
        var selectColor = ImGui.GetColorU32(ImGuiCol.TextSelectedBg);

        var selStart = Math.Min(state.Cursor, state.Anchor);
        var selEnd = Math.Max(state.Cursor, state.Anchor);

        foreach (var row in layout.Rows)
        {
            var y = origin.Y + row.Top;
            var baseX = origin.X + row.X;

            if (selEnd > selStart)
                DrawSelection(draw, row, selStart, selEnd, baseX, y, selectColor, layout.LineHeight);

            if (row.VisEnd > row.VisStart)
            {
                draw.AddText(new Vector2(baseX, y), textColor, row.Line.Visual[row.VisStart..row.VisEnd]);
            }
        }

        if (state.Active && (ImGui.GetTime() - state.CaretTime) % 1.0 < 0.55)
        {
            var x = origin.X + caretX;
            var y = origin.Y + caretRow.Top;

            draw.AddRectFilled(new Vector2(x, y), new Vector2(x + 1f, y + layout.LineHeight), textColor);
        }

        HandleInput(state, layout, origin);
    }

    private static void DrawSelection(ImDrawListPtr draw, Row row, int selStart, int selEnd, float baseX,
        float y, uint color, float lineHeight)
    {
        var runStart = -1;

        for (int v = row.VisStart; v <= row.VisEnd; v++)
        {
            var selected = false;

            if (v < row.VisEnd)
            {
                var logical = row.Line.Start + row.Line.Map[v];
                selected = logical >= selStart && logical < selEnd;
            }

            if (selected)
            {
                if (runStart < 0)
                    runStart = v;

                continue;
            }

            if (runStart >= 0)
            {
                var x1 = baseX + WidthRange(row.Line, row.VisStart, runStart);
                var x2 = baseX + WidthRange(row.Line, row.VisStart, v);

                draw.AddRectFilled(new Vector2(x1, y), new Vector2(x2, y + lineHeight), color);
                runStart = -1;
            }
        }
    }

    #endregion

    #region Input

    private static void HandleInput(State state, Layout layout, Vector2 origin)
    {
        var io = ImGui.GetIO();
        var mouse = ImGui.GetMousePos();
        var clicked = ImGui.IsMouseClicked(ImGuiMouseButton.Left);

        if (clicked)
        {
            if (state.Hovered)
            {
                if (!state.Active)
                    Activate(state);

                state.Cursor = HitTest(layout, origin, mouse);
                state.Anchor = state.Cursor;
                state.Dragging = true;
                state.CaretTime = ImGui.GetTime();
            }
            else if (state.Active)
            {
                Deactivate(state);
                return;
            }
        }

        if (state.Dragging)
        {
            if (ImGui.IsMouseDown(ImGuiMouseButton.Left))
            {
                var position = HitTest(layout, origin, mouse);

                if (position != state.Cursor)
                {
                    state.Cursor = position;
                    state.CaretTime = ImGui.GetTime();
                }
            }
            else
            {
                state.Dragging = false;
            }
        }

        if (!state.Active)
            return;

        if (ImGui.IsKeyPressed(ImGuiKey.Escape))
        {
            state.Text = state.Original;
            state.Cursor = Math.Min(state.Cursor, state.Text.Length);
            state.Anchor = state.Cursor;
            state.Changed = true;
            Deactivate(state);
            return;
        }

        // Tab leaves the box as well, so the edit is committed like any other deactivation
        if (ImGui.IsKeyPressed(ImGuiKey.Tab))
        {
            Deactivate(state);
            return;
        }

        var shift = io.KeyShift;

        if (io.KeyCtrl)
        {
            if (ImGui.IsKeyPressed(ImGuiKey.A))
            {
                state.Anchor = 0;
                state.Cursor = state.Text.Length;
            }
            else if (ImGui.IsKeyPressed(ImGuiKey.C))
            {
                Copy(state, false);
            }
            else if (ImGui.IsKeyPressed(ImGuiKey.X))
            {
                Copy(state, true);
            }
            else if (ImGui.IsKeyPressed(ImGuiKey.V))
            {
                Paste(state);
            }
            else if (ImGui.IsKeyPressed(ImGuiKey.Z))
            {
                Undo(state);
            }
            else if (ImGui.IsKeyPressed(ImGuiKey.Y))
            {
                Redo(state);
            }

            return;
        }

        // Characters typed this frame
        ref var queue = ref io.InputQueueCharacters;

        if (queue.Size > 0)
        {
            var typed = new StringBuilder(queue.Size);

            for (int i = 0; i < queue.Size; i++)
            {
                typed.Append(char.ConvertFromUtf32((int)queue[i]));
            }

            queue.Clear();

            var insert = typed.ToString().Replace("\r\n", "\n").Replace('\r', '\n');

            if (insert.Length > 0)
                Insert(state, insert);
        }

        if (ImGui.IsKeyPressed(ImGuiKey.Backspace, true))
        {
            DeleteBackward(state);
        }

        if (ImGui.IsKeyPressed(ImGuiKey.Delete, true))
        {
            DeleteForward(state);
        }

        if (ImGui.IsKeyPressed(ImGuiKey.Enter, true))
        {
            Insert(state, "\n");
        }

        if (ImGui.IsKeyPressed(ImGuiKey.LeftArrow, true))
        {
            MoveHorizontal(state, layout, -1, shift);
        }

        if (ImGui.IsKeyPressed(ImGuiKey.RightArrow, true))
        {
            MoveHorizontal(state, layout, 1, shift);
        }

        if (ImGui.IsKeyPressed(ImGuiKey.UpArrow, true))
        {
            MoveVertical(state, layout, -1, shift);
        }

        if (ImGui.IsKeyPressed(ImGuiKey.DownArrow, true))
        {
            MoveVertical(state, layout, 1, shift);
        }

        if (ImGui.IsKeyPressed(ImGuiKey.Home))
        {
            var atLine = layout.Lines[layout.LineAt(state.Cursor)];
            SetCursor(state, atLine.Start, shift);
        }

        if (ImGui.IsKeyPressed(ImGuiKey.End))
        {
            var atLine = layout.Lines[layout.LineAt(state.Cursor)];
            SetCursor(state, atLine.Start + atLine.Source.Length, shift);
        }
    }

    private static void Activate(State state)
    {
        state.Active = true;
        state.Original = state.Text;
        state.CaretTime = ImGui.GetTime();

        // Drop characters typed while the box wasn't focused
        ImGui.GetIO().InputQueueCharacters.Clear();
    }

    private static void Deactivate(State state)
    {
        state.Active = false;
        state.Dragging = false;
        state.Deactivated = true;
    }

    private static int HitTest(Layout layout, Vector2 origin, Vector2 mouse)
    {
        var rowIndex = (int)MathF.Floor((mouse.Y - origin.Y) / Math.Max(1f, layout.LineHeight));
        rowIndex = Math.Clamp(rowIndex, 0, layout.Rows.Count - 1);

        var row = layout.Rows[rowIndex];
        var x = mouse.X - origin.X - row.X;

        var best = row.VisStart;
        var bestDistance = float.MaxValue;

        for (int v = row.VisStart; v <= row.VisEnd; v++)
        {
            var position = WidthRange(row.Line, row.VisStart, v);
            var distance = MathF.Abs(position - x);

            if (distance < bestDistance)
            {
                bestDistance = distance;
                best = v;
            }
        }

        return row.Line.Start + layout.LogicalIndexForVisual(row.Line, best);
    }

    private static void SetCursor(State state, int position, bool extend)
    {
        state.Cursor = Math.Clamp(position, 0, state.Text.Length);

        if (!extend)
            state.Anchor = state.Cursor;

        state.CaretTime = ImGui.GetTime();
    }

    private static void MoveHorizontal(State state, Layout layout, int direction, bool extend)
    {
        var index = Math.Clamp(state.Cursor, 0, state.Text.Length);
        var line = layout.Lines[layout.LineAt(index)];
        var local = index - line.Start;
        var visual = layout.VisualIndexForLogical(line, local);

        var target = Math.Clamp(visual + direction, 0, line.Visual.Length);

        SetCursor(state, line.Start + layout.LogicalIndexForVisual(line, target), extend);
    }

    private static void MoveVertical(State state, Layout layout, int direction, bool extend)
    {
        var index = Math.Clamp(state.Cursor, 0, state.Text.Length);
        var lineIndex = layout.LineAt(index);
        var line = layout.Lines[lineIndex];
        var visual = layout.VisualIndexForLogical(line, index - line.Start);
        var row = layout.RowForVisual(line, visual);
        var rowIndex = layout.Rows.IndexOf(row);
        var target = layout.Rows[Math.Clamp(rowIndex + direction, 0, layout.Rows.Count - 1)];

        var x = CaretX(layout, row, visual);
        var best = target.VisStart;
        var bestDistance = float.MaxValue;

        for (int v = target.VisStart; v <= target.VisEnd; v++)
        {
            var distance = MathF.Abs(CaretX(layout, target, v) - x);

            if (distance < bestDistance)
            {
                bestDistance = distance;
                best = v;
            }
        }

        SetCursor(state, target.Line.Start + layout.LogicalIndexForVisual(target.Line, best), extend);
    }

    #endregion

    #region Editing

    private static void Insert(State state, string insert)
    {
        var start = Math.Min(state.Cursor, state.Anchor);
        var end = Math.Max(state.Cursor, state.Anchor);

        Replace(state, start, end, insert);
    }

    private static void DeleteBackward(State state)
    {
        var start = Math.Min(state.Cursor, state.Anchor);
        var end = Math.Max(state.Cursor, state.Anchor);

        if (start == end)
        {
            if (start == 0)
                return;

            start--;

            // Keep surrogate pairs together
            if (start > 0 && char.IsLowSurrogate(state.Text[start]) && char.IsHighSurrogate(state.Text[start - 1]))
                start--;
        }

        Replace(state, start, end, "");
    }

    private static void DeleteForward(State state)
    {
        var start = Math.Min(state.Cursor, state.Anchor);
        var end = Math.Max(state.Cursor, state.Anchor);

        if (start == end)
        {
            if (end >= state.Text.Length)
                return;

            end++;

            if (end < state.Text.Length && char.IsLowSurrogate(state.Text[end]) && char.IsHighSurrogate(state.Text[end - 1]))
                end++;
        }

        Replace(state, start, end, "");
    }

    private static void Replace(State state, int start, int end, string insert)
    {
        start = Math.Clamp(start, 0, state.Text.Length);
        end = Math.Clamp(end, start, state.Text.Length);

        PushUndo(state);

        state.Text = string.Concat(state.Text.AsSpan(0, start), insert, state.Text.AsSpan(end));
        state.Cursor = start + insert.Length;
        state.Anchor = state.Cursor;
        state.Changed = true;
        state.CaretTime = ImGui.GetTime();
    }

    private static void PushUndo(State state)
    {
        state.Undo.Add((state.Text, state.Cursor, state.Anchor));

        if (state.Undo.Count > 200)
            state.Undo.RemoveAt(0);

        state.Redo.Clear();
    }

    private static void Undo(State state)
    {
        if (state.Undo.Count == 0)
            return;

        state.Redo.Add((state.Text, state.Cursor, state.Anchor));

        var (text, cursor, anchor) = state.Undo[^1];
        state.Undo.RemoveAt(state.Undo.Count - 1);

        state.Text = text;
        state.Cursor = Math.Clamp(cursor, 0, text.Length);
        state.Anchor = Math.Clamp(anchor, 0, text.Length);
        state.Changed = true;
    }

    private static void Redo(State state)
    {
        if (state.Redo.Count == 0)
            return;

        state.Undo.Add((state.Text, state.Cursor, state.Anchor));

        var (text, cursor, anchor) = state.Redo[^1];
        state.Redo.RemoveAt(state.Redo.Count - 1);

        state.Text = text;
        state.Cursor = Math.Clamp(cursor, 0, text.Length);
        state.Anchor = Math.Clamp(anchor, 0, text.Length);
        state.Changed = true;
    }

    private static void Copy(State state, bool cut)
    {
        var start = Math.Min(state.Cursor, state.Anchor);
        var end = Math.Max(state.Cursor, state.Anchor);

        if (start == end)
            return;

        ImGui.SetClipboardText(state.Text[start..end]);

        if (cut)
            Replace(state, start, end, "");
    }

    private static void Paste(State state)
    {
        var clipboard = ImGui.GetClipboardTextS();

        if (string.IsNullOrEmpty(clipboard))
            return;

        var text = clipboard.Replace("\r\n", "\n").Replace('\r', '\n');

        Insert(state, text);
    }

    #endregion
}
