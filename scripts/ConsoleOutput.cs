using System;
using System.Text;
using System.Text.RegularExpressions;

internal sealed class ConsoleOutput
{
    internal const int Width = 160, Height = 40;
    readonly StringBuilder[] rows = new StringBuilder[Height];
    readonly string[] emitted = new string[Height];
    readonly Action<string> write;
    readonly StringBuilder escape = new StringBuilder();
    int row, column;

    public ConsoleOutput(Action<string> write)
    {
        this.write = write;
        for (int i = 0; i < rows.Length; i++) rows[i] = new StringBuilder();
    }

    void Emit(int index)
    {
        var text = rows[index].ToString().TrimEnd();
        if (text.Length != 0 && text != emitted[index]) { write(text); emitted[index] = text; }
    }

    void Scroll(int count)
    {
        count = Math.Min(rows.Length, count);
        for (int i = 0; i < rows.Length; i++)
        {
            rows[i] = i + count < rows.Length ? rows[i + count] : new StringBuilder();
            emitted[i] = i + count < rows.Length ? emitted[i + count] : null;
        }
    }

    void NextLine()
    {
        Emit(row);
        if (row == Height - 1) Scroll(1); else row++;
    }

    void Move(int target)
    {
        target = Math.Max(0, Math.Min(rows.Length - 1, target));
        if (row != target) Emit(row);
        row = target;
    }

    void Control(string sequence)
    {
        if (sequence.Length < 3 || sequence[1] != '[' || sequence[2] == '?') return;
        var values = sequence.Substring(2, sequence.Length - 3).Split(';');
        int first, second;
        int.TryParse(values[0], out first);
        if (values.Length < 2 || !int.TryParse(values[1], out second)) second = 0;
        int count = Math.Min(Width, Math.Max(1, first));
        switch (sequence[sequence.Length - 1])
        {
            case 'H': case 'f': Move(count - 1); column = Math.Max(1, second) - 1; break;
            case 'G': column = count - 1; break;
            case 'A': Move(row - count); break;
            case 'B': Move(row + count); break;
            case 'C': column += count; break;
            case 'D': column = Math.Max(0, column - count); break;
            case 'E': Move(row + count); column = 0; break;
            case 'F': Move(row - count); column = 0; break;
            case 'K':
                if (first == 2) rows[row].Clear();
                else if (first == 0 && column < rows[row].Length) rows[row].Length = column;
                else if (first == 1) for (int i = 0; i <= column && i < rows[row].Length; i++) rows[row][i] = ' ';
                break;
            case 'J':
                if (first == 2 || first == 3)
                    for (int i = 0; i < rows.Length; i++) { rows[i].Clear(); emitted[i] = null; }
                break;
            case 'S': Scroll(count); break;
        }
        column = Math.Min(Width - 1, column);
    }

    public void Read(char[] buffer, int count)
    {
        for (int i = 0; i < count; i++)
        {
            char value = buffer[i];
            if (value == '\x1b' || escape.Length != 0)
            {
                if (escape.Length >= 4096) escape.Clear();
                escape.Append(value);
                if (escape.Length > 2 && (escape[1] == '[' && value >= '@' && value <= '~' ||
                    escape[1] == ']' && (value == '\a' || value == '\\' && escape[escape.Length - 2] == '\x1b')) ||
                    escape.Length == 2 && escape[1] != '[' && escape[1] != ']')
                { Control(escape.ToString()); escape.Clear(); }
                continue;
            }
            if (value == '\r') { column = 0; continue; }
            if (value == '\n')
            {
                NextLine();
                continue;
            }
            if (value == '\b') { column = Math.Max(0, column - 1); continue; }
            if (value == '\t') { column = Math.Min(Width - 1, (column / 8 + 1) * 8); continue; }
            if (value < ' ') continue;
            while (rows[row].Length <= column) rows[row].Append(' ');
            rows[row][column++] = value;
            if (column == Width)
            { column = 0; NextLine(); }
        }
        for (int i = 0; i < rows.Length; i++)
            if (Regex.IsMatch(rows[i].ToString(), @"^\s*\[[=\s]*\d+(?:\.\d+)?%[=\s]*\]\s*$")) Emit(i);
    }

    public void Flush() { for (int i = 0; i < rows.Length; i++) Emit(i); }
}
