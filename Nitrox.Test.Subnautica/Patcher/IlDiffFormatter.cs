using System.Globalization;
using System.Reflection.Emit;
using System.Text;
using HarmonyLib;

namespace Nitrox.Test.Subnautica.Patcher;

public static class IlDiffFormatter
{
    private const int DEFAULT_CONTEXT_LINES = 3;

    private static readonly Dictionary<Type, string> primitiveTypeNames = new()
    {
        [typeof(void)] = "void",
        [typeof(bool)] = "bool",
        [typeof(byte)] = "byte",
        [typeof(sbyte)] = "sbyte",
        [typeof(short)] = "short",
        [typeof(ushort)] = "ushort",
        [typeof(int)] = "int",
        [typeof(uint)] = "uint",
        [typeof(long)] = "long",
        [typeof(ulong)] = "ulong",
        [typeof(float)] = "float",
        [typeof(double)] = "double",
        [typeof(decimal)] = "decimal",
        [typeof(char)] = "char",
        [typeof(string)] = "string",
        [typeof(object)] = "object",
    };

    public static string FormatMethodDiff(
        MethodBase targetMethod,
        IReadOnlyList<CodeInstruction> original,
        IReadOnlyList<CodeInstruction> transformed,
        int contextLines = DEFAULT_CONTEXT_LINES)
    {
        Dictionary<Label, string> labelNames = BuildLabelMap(original, transformed);

        string[] originalLines = original.Select(i => FormatInstruction(i, labelNames)).ToArray();
        string[] transformedLines = transformed.Select(i => FormatInstruction(i, labelNames)).ToArray();

        List<DiffOp> ops = ComputeDiff(originalLines, transformedLines);
        List<Hunk> hunks = BuildHunks(ops, contextLines);

        int delta = transformed.Count - original.Count;
        string deltaText = delta switch
        {
            > 0 => $"+{delta.ToString(CultureInfo.InvariantCulture)}",
            < 0 => delta.ToString(CultureInfo.InvariantCulture),
            _ => "0"
        };

        StringBuilder sb = new();
        sb.Append("Target: ").Append(FormatMethod(targetMethod)).Append('\n');
        sb.Append("Delta: ").Append(deltaText).Append(" instructions\n");

        for (int h = 0; h < hunks.Count; h++)
        {
            sb.Append('\n');
            sb.Append("@@ hunk ").Append((h + 1).ToString(CultureInfo.InvariantCulture)).Append(" @@\n");
            foreach (DiffOp op in hunks[h].Ops)
            {
                char prefix = op.Kind switch
                {
                    DiffKind.Equal => ' ',
                    DiffKind.Delete => '-',
                    DiffKind.Insert => '+',
                    _ => ' '
                };
                sb.Append(prefix).Append(' ').Append(op.Line).Append('\n');
            }
        }

        return sb.ToString().TrimEnd('\n');
    }

    public static bool HasDifferences(
        IReadOnlyList<CodeInstruction> original,
        IReadOnlyList<CodeInstruction> transformed)
    {
        Dictionary<Label, string> labelNames = BuildLabelMap(original, transformed);
        if (original.Count != transformed.Count)
        {
            return true;
        }

        for (int i = 0; i < original.Count; i++)
        {
            if (FormatInstruction(original[i], labelNames) != FormatInstruction(transformed[i], labelNames))
            {
                return true;
            }
        }

        return false;
    }

    private static Dictionary<Label, string> BuildLabelMap(
        IReadOnlyList<CodeInstruction> original,
        IReadOnlyList<CodeInstruction> transformed)
    {
        Dictionary<Label, string> map = [];
        int originalCounter = 0;
        foreach (CodeInstruction instr in original)
        {
            RegisterInstructionLabels(instr, map, "L", ref originalCounter);
        }

        int newCounter = 0;
        foreach (CodeInstruction instr in transformed)
        {
            RegisterInstructionLabels(instr, map, "L_new", ref newCounter);
        }

        return map;
    }

    private static void RegisterInstructionLabels(
        CodeInstruction instr,
        Dictionary<Label, string> map,
        string prefix,
        ref int counter)
    {
        foreach (Label label in instr.labels)
        {
            if (!map.ContainsKey(label))
            {
                map[label] = $"{prefix}{counter.ToString(CultureInfo.InvariantCulture)}";
                counter++;
            }
        }

        if (instr.operand is Label singleLabel && !map.ContainsKey(singleLabel))
        {
            map[singleLabel] = $"{prefix}{counter.ToString(CultureInfo.InvariantCulture)}";
            counter++;
        }
        else if (instr.operand is Label[] switchLabels)
        {
            foreach (Label switchLabel in switchLabels)
            {
                if (!map.ContainsKey(switchLabel))
                {
                    map[switchLabel] = $"{prefix}{counter.ToString(CultureInfo.InvariantCulture)}";
                    counter++;
                }
            }
        }
    }

    private static string FormatInstruction(CodeInstruction instr, Dictionary<Label, string> labelNames)
    {
        StringBuilder sb = new();

        if (instr.blocks is { Count: > 0 })
        {
            foreach (ExceptionBlock block in instr.blocks)
            {
                sb.Append('[').Append(FormatExceptionBlock(block)).Append("] ");
            }
        }

        if (instr.labels is { Count: > 0 })
        {
            sb.Append('[');
            for (int i = 0; i < instr.labels.Count; i++)
            {
                if (i > 0)
                {
                    sb.Append(", ");
                }
                sb.Append(labelNames[instr.labels[i]]);
            }
            sb.Append(":] ");
        }

        sb.Append(instr.opcode.Name);

        if (instr.operand != null)
        {
            sb.Append(' ').Append(FormatOperand(instr.operand, labelNames));
        }

        return sb.ToString();
    }

    private static string FormatExceptionBlock(ExceptionBlock block)
    {
        return block.catchType != null
            ? $"{block.blockType} {FormatType(block.catchType)}"
            : block.blockType.ToString();
    }

    private static string FormatOperand(object operand, Dictionary<Label, string> labelNames)
    {
        return operand switch
        {
            Label label => labelNames[label],
            Label[] labels => $"[{string.Join(", ", labels.Select(l => labelNames[l]))}]",
            MethodBase method => FormatMethod(method),
            FieldInfo field => $"{FormatType(field.DeclaringType)}::{field.Name}",
            Type type => FormatType(type),
            LocalVariableInfo local => $"V_{local.LocalIndex.ToString(CultureInfo.InvariantCulture)} ({FormatType(local.LocalType)})",
            string s => FormatStringLiteral(s),
            float f => $"{f.ToString("R", CultureInfo.InvariantCulture)}f",
            double d => d.ToString("R", CultureInfo.InvariantCulture),
            IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
            _ => operand.ToString() ?? string.Empty
        };
    }

    private static string FormatMethod(MethodBase method)
    {
        StringBuilder sb = new();
        if (method.DeclaringType != null)
        {
            sb.Append(FormatType(method.DeclaringType)).Append("::");
        }

        sb.Append(method.Name);

        if (method.IsGenericMethod)
        {
            Type[] genArgs = method.GetGenericArguments();
            sb.Append('<').Append(string.Join(", ", genArgs.Select(FormatType))).Append('>');
        }

        ParameterInfo[] parameters = method.GetParameters();
        sb.Append('(').Append(string.Join(", ", parameters.Select(p => FormatType(p.ParameterType)))).Append(')');
        return sb.ToString();
    }

    private static string FormatType(Type type)
    {
        if (type == null)
        {
            return string.Empty;
        }

        if (primitiveTypeNames.TryGetValue(type, out string primitive))
        {
            return primitive;
        }

        if (type.IsByRef)
        {
            return $"{FormatType(type.GetElementType())}&";
        }

        if (type.IsPointer)
        {
            return $"{FormatType(type.GetElementType())}*";
        }

        if (type.IsArray)
        {
            int rank = type.GetArrayRank();
            return $"{FormatType(type.GetElementType())}[{new string(',', rank - 1)}]";
        }

        if (type.IsGenericParameter)
        {
            return type.Name;
        }

        string name = StripGenericArity(type.Name);
        Type[] allGenericArgs = type.IsGenericType ? type.GetGenericArguments() : [];

        string prefix;
        int parentGenericCount = 0;
        if (type.IsNested && type.DeclaringType != null)
        {
            Type declaring = type.DeclaringType;
            if (declaring.IsGenericType)
            {
                parentGenericCount = declaring.GetGenericArguments().Length;
                if (declaring.IsGenericTypeDefinition && allGenericArgs.Length >= parentGenericCount)
                {
                    declaring = declaring.MakeGenericType(allGenericArgs.Take(parentGenericCount).ToArray());
                }
            }
            prefix = $"{FormatType(declaring)}+";
        }
        else
        {
            prefix = string.IsNullOrEmpty(type.Namespace) ? string.Empty : $"{type.Namespace}.";
        }

        int ownGenericCount = allGenericArgs.Length - parentGenericCount;
        if (ownGenericCount > 0)
        {
            string args = string.Join(", ", allGenericArgs.Skip(parentGenericCount).Select(FormatType));
            return $"{prefix}{name}<{args}>";
        }

        return $"{prefix}{name}";
    }

    private static string StripGenericArity(string name)
    {
        int backtick = name.IndexOf('`');
        return backtick >= 0 ? name[..backtick] : name;
    }

    private static string FormatStringLiteral(string value)
    {
        StringBuilder sb = new(value.Length + 2);
        sb.Append('"');
        foreach (char c in value)
        {
            sb.Append(c switch
            {
                '\\' => "\\\\",
                '"' => "\\\"",
                '\r' => "\\r",
                '\n' => "\\n",
                '\t' => "\\t",
                '\0' => "\\0",
                _ => c.ToString()
            });
        }
        sb.Append('"');
        return sb.ToString();
    }

    private static List<DiffOp> ComputeDiff(IReadOnlyList<string> a, IReadOnlyList<string> b)
    {
        int prefix = 0;
        int minLen = Math.Min(a.Count, b.Count);
        while (prefix < minLen && a[prefix] == b[prefix])
        {
            prefix++;
        }

        int suffix = 0;
        while (suffix < minLen - prefix && a[a.Count - 1 - suffix] == b[b.Count - 1 - suffix])
        {
            suffix++;
        }

        List<DiffOp> result = new(a.Count + b.Count);
        for (int i = 0; i < prefix; i++)
        {
            result.Add(new DiffOp(DiffKind.Equal, a[i]));
        }

        int n = a.Count - prefix - suffix;
        int m = b.Count - prefix - suffix;
        if (n > 0 || m > 0)
        {
            List<DiffOp> middle = ComputeMyersMiddle(a, prefix, n, b, prefix, m);
            NormalizeAdjacentEdits(middle);
            result.AddRange(middle);
        }

        for (int i = a.Count - suffix; i < a.Count; i++)
        {
            result.Add(new DiffOp(DiffKind.Equal, a[i]));
        }

        return result;
    }

    private static List<DiffOp> ComputeMyersMiddle(
        IReadOnlyList<string> a,
        int aStart,
        int n,
        IReadOnlyList<string> b,
        int bStart,
        int m)
    {
        if (n == 0)
        {
            List<DiffOp> inserts = new(m);
            for (int j = 0; j < m; j++)
            {
                inserts.Add(new DiffOp(DiffKind.Insert, b[bStart + j]));
            }
            return inserts;
        }

        if (m == 0)
        {
            List<DiffOp> deletes = new(n);
            for (int i = 0; i < n; i++)
            {
                deletes.Add(new DiffOp(DiffKind.Delete, a[aStart + i]));
            }
            return deletes;
        }

        int max = n + m;
        int offset = max;
        int[] v = new int[2 * max + 1];
        List<int[]> trace = new();

        bool found = false;
        for (int d = 0; d <= max && !found; d++)
        {
            trace.Add((int[])v.Clone());
            for (int k = -d; k <= d; k += 2)
            {
                int x = (k == -d || (k != d && v[offset + k - 1] < v[offset + k + 1]))
                    ? v[offset + k + 1]
                    : v[offset + k - 1] + 1;
                int y = x - k;

                while (x < n && y < m && a[aStart + x] == b[bStart + y])
                {
                    x++;
                    y++;
                }

                v[offset + k] = x;

                if (x >= n && y >= m)
                {
                    found = true;
                    break;
                }
            }
        }

        List<DiffOp> reversed = new(n + m);
        int curX = n;
        int curY = m;

        for (int d = trace.Count - 1; d >= 0; d--)
        {
            int[] vPrev = trace[d];
            int k = curX - curY;

            if (d == 0)
            {
                while (curX > 0 && curY > 0)
                {
                    reversed.Add(new DiffOp(DiffKind.Equal, a[aStart + curX - 1]));
                    curX--;
                    curY--;
                }
                break;
            }

            int prevK = (k == -d || (k != d && vPrev[offset + k - 1] < vPrev[offset + k + 1]))
                ? k + 1
                : k - 1;
            int prevX = vPrev[offset + prevK];
            int prevY = prevX - prevK;

            while (curX > prevX && curY > prevY)
            {
                reversed.Add(new DiffOp(DiffKind.Equal, a[aStart + curX - 1]));
                curX--;
                curY--;
            }

            if (curX == prevX)
            {
                reversed.Add(new DiffOp(DiffKind.Insert, b[bStart + prevY]));
                curY = prevY;
            }
            else
            {
                reversed.Add(new DiffOp(DiffKind.Delete, a[aStart + prevX]));
                curX = prevX;
            }
        }

        reversed.Reverse();
        return reversed;
    }

    private static void NormalizeAdjacentEdits(List<DiffOp> ops)
    {
        int i = 0;
        while (i < ops.Count)
        {
            if (ops[i].Kind == DiffKind.Equal)
            {
                i++;
                continue;
            }

            int start = i;
            while (i < ops.Count && ops[i].Kind != DiffKind.Equal)
            {
                i++;
            }

            // Order deletes before inserts within each contiguous edit block for clean unified-diff readability.
            List<DiffOp> deletes = [];
            List<DiffOp> inserts = [];
            for (int j = start; j < i; j++)
            {
                if (ops[j].Kind == DiffKind.Delete)
                {
                    deletes.Add(ops[j]);
                }
                else
                {
                    inserts.Add(ops[j]);
                }
            }

            int write = start;
            foreach (DiffOp del in deletes)
            {
                ops[write++] = del;
            }
            foreach (DiffOp ins in inserts)
            {
                ops[write++] = ins;
            }
        }
    }

    private static List<Hunk> BuildHunks(IReadOnlyList<DiffOp> ops, int contextLines)
    {
        List<(int Start, int End)> ranges = [];
        for (int i = 0; i < ops.Count; i++)
        {
            if (ops[i].Kind == DiffKind.Equal)
            {
                continue;
            }

            int start = Math.Max(0, i - contextLines);
            int end = Math.Min(ops.Count - 1, i + contextLines);

            if (ranges.Count > 0 && start <= ranges[^1].End + 1)
            {
                ranges[^1] = (ranges[^1].Start, Math.Max(ranges[^1].End, end));
            }
            else
            {
                ranges.Add((start, end));
            }
        }

        List<Hunk> hunks = new(ranges.Count);
        foreach ((int start, int end) in ranges)
        {
            List<DiffOp> hunkOps = new(end - start + 1);
            for (int i = start; i <= end; i++)
            {
                hunkOps.Add(ops[i]);
            }
            hunks.Add(new Hunk(hunkOps));
        }

        return hunks;
    }

    private enum DiffKind
    {
        Equal,
        Delete,
        Insert
    }

    private readonly record struct DiffOp(DiffKind Kind, string Line);

    private readonly record struct Hunk(IReadOnlyList<DiffOp> Ops);
}
