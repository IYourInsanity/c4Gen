using System.Collections;
using System.Reflection;
using MoonSharp.Interpreter;

namespace Tools.C4Gen.Rules;

/// <summary>
/// Исправление MoonSharp 2.0.0 (последний релиз в NuGet): место вызова (ScriptExecutionContext.CallingLocation и
/// CallingSourceRef кадров стека) берётся с инструкции ПОСЛЕ Call, а у оператора-вызова (`show(x)`, `override "grpc"`)
/// это Pop, у которого место намеренно стёрто (RemoveBreakpointStop). Итог — у вызовов-операторов нет строки правила.
/// В новых версиях MoonSharp берётся инструкция Call (instructionPtr - 1). Здесь Pop после Call получает место вызова —
/// то же самое, что даёт исправленный MoonSharp. Через рефлексию: ByteCode и Instruction в MoonSharp внутренние.
/// </summary>
internal static class MoonSharpFix
{
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private static readonly FieldInfo? ByteCodeField = typeof(Script).GetField("m_ByteCode", Any);

    /// <summary>Pop без места сразу после Call/ThisCall → место этого Call. Повторный вызов безопасен.</summary>
    public static void RestoreCallLocations(Script script)
    {
        try
        {
            if (ByteCodeField?.GetValue(script) is not { } byteCode) return;
            if (byteCode.GetType().GetField("Code", Any)?.GetValue(byteCode) is not IList code || code.Count < 2) return;
            var type = code[0]!.GetType();
            var opField = type.GetField("OpCode", Any);
            var refField = type.GetField("SourceCodeRef", Any);
            if (opField is null || refField is null) return;
            for (var i = 1; i < code.Count; i++)
            {
                var instruction = code[i];
                if (refField.GetValue(instruction) is not null || opField.GetValue(instruction)?.ToString() != "Pop") continue;
                var previous = code[i - 1];
                if (opField.GetValue(previous)?.ToString() is "Call" or "ThisCall" && refField.GetValue(previous) is { } location)
                    refField.SetValue(instruction, location);
            }
        }
        catch (Exception)
        {
            // другая сборка MoonSharp — без исправления: места без строки, правила работают
        }
    }
}
