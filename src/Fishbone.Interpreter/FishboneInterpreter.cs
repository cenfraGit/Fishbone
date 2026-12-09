// --------------------------------------------------------------------------------
// FishboneInterpreter.cs
//
// the tree-walking interpreter implementation used to evaluate a fishbone AST.
//
// there's mainly a single Evaluate method which takes in an AstNode and dispatches
// it to the correct Evaluate* method. it can be used to evaluate a whole program
// --------------------------------------------------------------------------------

using Fishbone.Ast;
using Fishbone.Debugging;
using System.Collections;
using System.Globalization;
using System.Numerics;
using System.Reflection;
using System.Runtime.ExceptionServices;

namespace Fishbone.Interpreter;

public class FishboneInterpreter
{
    // --------------------------------------------------------------------------------
    // fields and properties
    // --------------------------------------------------------------------------------

    private readonly CancellationToken _cancellationToken;
    private readonly IFishboneDebugger _debugger;
    private readonly IReadOnlyDictionary<Type, FishboneTypeConverter> _typeConverters;
    private static readonly object DebuggerReportedKey = new();

    // dynamic nesting depth of script 'try' blocks: while > 0, exceptions are not reported to
    // the debugger because the script will observe them (or they re-surface past the try)
    private int _tryDepth;

    // exceptions currently bound by enclosing catch blocks; the top is what a bare 'throw;' rethrows
    private readonly Stack<Exception> _activeCatchExceptions = new();

    // when false, the '.' operator is disabled entirely (see FishboneConfiguration.EnableMemberAccess)
    private readonly bool _enableMemberAccess;

    // return, break and continue don't throw, they set this. every block they're in stops
    // early (EvaluateBlock), and the loop or function they belong to clears it
    // (LeaveLoop, EvaluateFunctionBody)
    private ControlSignal _signal;
    private object? _returnValue;

    private enum ControlSignal { None, Return, Break, Continue }

    // --------------------------------------------------------------------------------
    // constructors
    // --------------------------------------------------------------------------------

    public FishboneInterpreter(
        CancellationToken cancellationToken = default,
        IFishboneDebugger? debugger = null,
        IReadOnlyDictionary<Type, FishboneTypeConverter>? typeConverters = null,
        bool enableMemberAccess = true)
    {
        _cancellationToken = cancellationToken;
        _debugger = debugger ?? NullFishboneDebugger.Instance;
        _typeConverters = typeConverters ?? new Dictionary<Type, FishboneTypeConverter>();
        _enableMemberAccess = enableMemberAccess;
    }

    // --------------------------------------------------------------------------------
    // dispatch
    // --------------------------------------------------------------------------------

    public object Evaluate(FishboneEnvironment env, AstNode node)
    {
        ArgumentNullException.ThrowIfNull(node);

        _cancellationToken.ThrowIfCancellationRequested();

        try
        {
            return node switch
            {
                ProgramNode programNode => EvaluateProgram(env, programNode),
                LiteralNode literal => literal.Value,
                IdentifierNode identifier => EvaluateIdentifier(env, identifier),
                DeclarationNode declaration => EvaluateDeclaration(env, declaration),
                AssignmentNode assignment => EvaluateAssignment(env, assignment),
                IndexedAssignmentNode indexedAssignment => EvaluateIndexedAssignment(env, indexedAssignment),
                MemberAssignmentNode memberAssignment => EvaluateMemberAssignment(env, memberAssignment),
                UnaryOpNode unary => EvaluateUnary(env, unary),
                BinaryOpNode binary => EvaluateBinary(env, binary),
                CastNode castNode => EvaluateCast(env, castNode)!,
                InterpolatedStringNode interpolated => EvaluateInterpolatedString(env, interpolated),
                IfNode ifNode => EvaluateIf(env, ifNode),
                WhileNode whileNode => EvaluateWhile(env, whileNode),
                ForeachNode foreachNode => EvaluateForeach(env, foreachNode),
                ForNode forNode => EvaluateFor(env, forNode),
                BlockNode block => EvaluateBlock(env, block),
                FunctionDefinitionNode functionDefinition => EvaluateFunctionDefinition(env, functionDefinition),
                CallNode callNode => EvaluateCallNode(env, callNode),
                ListNode listNode => EvaluateListNode(env, listNode),
                DictionaryNode dictionaryNode => EvaluateDictionaryNode(env, dictionaryNode),
                IndexingNode indexingNode => EvaluateIndexingNode(env, indexingNode),
                MemberAccessNode memberAccessNode => EvaluateMemberAccessNode(env, memberAccessNode),
                ReturnNode returnNode => EvaluateReturn(env, returnNode),
                BreakNode breakNode => EvaluateBreak(env, breakNode),
                ContinueNode continueNode => EvaluateContinue(env, continueNode),
                TryNode tryNode => EvaluateTry(env, tryNode),
                ThrowNode throwNode => EvaluateThrow(env, throwNode),
                _ => throw new NotImplementedException($"Execution for {node.GetType().Name} not yet implemented.")
            };
        }
        catch (Exception exception) when (ShouldReport(exception))
        {
            // while inside a script 'try', skip debugger reporting: the script observes the
            // exception through 'catch', or it is reported once it escapes past the try
            if (_tryDepth == 0)
                _debugger.OnRuntimeException(exception, node, env);

            if (exception is FishboneRuntimeException { Line: > 0 })
            {
                if (_tryDepth == 0)
                    exception.Data[DebuggerReportedKey] = true;
                throw;
            }

            // attach the failing node's location: language-diagnosed errors are thrown with a
            // message only (and keep a null inner), while foreign exceptions become the inner
            var wrapped = exception is FishboneRuntimeException unlocated
                ? new FishboneRuntimeException(unlocated.Message, node.Line, node.Column, unlocated.InnerException)
                : new FishboneRuntimeException(exception.Message, node.Line, node.Column, exception);
            if (_tryDepth == 0)
                wrapped.Data[DebuggerReportedKey] = true;
            throw wrapped;
        }
    }

    internal void OnFunctionEnter(string functionName, FishboneEnvironment environment) =>
        _debugger.OnFunctionEnter(functionName, environment);

    internal void OnFunctionExit(string functionName) => _debugger.OnFunctionExit(functionName);

    private static bool ShouldReport(Exception exception) =>
        exception is not OperationCanceledException && !exception.Data.Contains(DebuggerReportedKey);

    // --------------------------------------------------------------------------------
    // identifiers
    // --------------------------------------------------------------------------------

    internal object EvaluateIdentifier(FishboneEnvironment env, IdentifierNode identifier)
    {
        if (ReservedTypes.PrimitiveTypeNames.TryGetValue(identifier.Name, out Type? primitiveType))
            return new RegisteredType(primitiveType);

        return env.GetValue(identifier.Name);
    }

    // --------------------------------------------------------------------------------
    // declarations and assignment
    // --------------------------------------------------------------------------------

    internal object EvaluateDeclaration(FishboneEnvironment env, DeclarationNode node)
    {
        // eval right side
        object rawValue = Evaluate(env, node.Value);

        // declare
        env.Declare(node.Name, rawValue);

        return rawValue;
    }

    internal object EvaluateAssignment(FishboneEnvironment env, AssignmentNode node)
    {
        // eval right side
        object rawValue = Evaluate(env, node.Value);

        // assign
        env.Assign(node.Name, rawValue);

        return rawValue;
    }

    internal object EvaluateIndexedAssignment(FishboneEnvironment env, IndexedAssignmentNode node)
    {
        object? target = Evaluate(env, node.Target);
        object? index = Evaluate(env, node.Index);
        object? value = Evaluate(env, node.Value);

        SetIndexedValue(target, index, value);
        return value!;
    }

    internal object EvaluateMemberAssignment(FishboneEnvironment env, MemberAssignmentNode node)
    {
        if (!_enableMemberAccess)
            throw new FishboneRuntimeException(
                $"Member access ('.{node.MemberName}') is disabled by the host configuration.");

        var target = Evaluate(env, node.Target);
        if (target is null)
            throw new FishboneRuntimeException($"Cannot assign member '{node.MemberName}' on null.");
        if (target is FishboneNamespace ns)
            throw new FishboneRuntimeException($"Cannot assign '{node.MemberName}' in namespace '{ns.Name}'. Namespaces are read-only.");

        var value = Evaluate(env, node.Value);

        // same lookup as reading a member: a registered type means static members
        var isStatic = target is RegisteredType;
        var lookupType = target is RegisteredType registeredType ? registeredType.Type : target.GetType();
        var instance = isStatic ? null : target;

        // a struct read from a member, call or index is a copy, so setting a member on it
        // would be lost. only a variable holds the struct itself (like C# error CS1612)
        if (!isStatic && lookupType.IsValueType && node.Target is not IdentifierNode)
            throw new FishboneRuntimeException(
                $"Cannot assign '{node.MemberName}' on a copy of struct '{lookupType.Name}'. " +
                "Store it in a variable, change it there, and assign it back.");

        var member = ReflectionCache.ResolveMember(lookupType, node.MemberName, isStatic);

        Type memberType;
        if (member.Property is not null)
        {
            if (member.Property.SetMethod is not { IsPublic: true })
                throw new FishboneRuntimeException($"Property '{node.MemberName}' on type '{lookupType.Name}' is read-only.");
            memberType = member.Property.PropertyType;
        }
        else if (member.Field is not null)
        {
            if (member.Field.IsInitOnly || member.Field.IsLiteral)
                throw new FishboneRuntimeException($"Field '{node.MemberName}' on type '{lookupType.Name}' is read-only.");
            memberType = member.Field.FieldType;
        }
        else if (member.Methods is not null)
            throw new FishboneRuntimeException($"'{node.MemberName}' on type '{lookupType.Name}' is a method and can't be assigned.");
        else
            throw new FishboneRuntimeException($"Type '{lookupType.Name}' does not have a public member named '{node.MemberName}'.");

        if (!TryConvertArgument(value, memberType, out var converted))
            throw new FishboneRuntimeException(
                $"Cannot assign a value of type '{value?.GetType().Name ?? "null"}' to '{node.MemberName}' of type '{memberType.Name}'.");

        if (member.Property is not null)
            member.Property.SetValue(instance, converted);
        else
            member.Field!.SetValue(instance, converted);

        return value!;
    }

    // --------------------------------------------------------------------------------
    // operators
    // --------------------------------------------------------------------------------

    internal object EvaluateUnary(FishboneEnvironment env, UnaryOpNode node)
    {
        dynamic right = Evaluate(env, node.Right);

        try
        {
            return node.Operator switch
            {
                "-" => checked(-right),
                "not" => !IsTruthy(right),
                _ => throw new FishboneRuntimeException($"Unknown unary operator: {node.Operator}")
            };
        }
        catch (OverflowException) when (right is int or long)
        {
            throw new FishboneRuntimeException(DescribeOverflow("-", right is long, "-(a as long)"));
        }
    }

    internal object EvaluateBinary(FishboneEnvironment env, BinaryOpNode node)
    {
        dynamic left = Evaluate(env, node.Left);

        if (node.Operator == "and")
            return IsTruthy(left) && IsTruthy(Evaluate(env, node.Right));

        if (node.Operator == "or")
            return IsTruthy(left) || IsTruthy(Evaluate(env, node.Right));

        if (node.Operator == "xor")
            return IsTruthy(left) != IsTruthy(Evaluate(env, node.Right));

        dynamic right = Evaluate(env, node.Right);

        static object Divide(dynamic left, dynamic right)
        {
            // '/' is always true division, whatever the integer widths involved
            if (left is int or long && right is int or long)
                return Convert.ToDouble(left) / Convert.ToDouble(right);
            return left / right;
        }

        // equality never throws on mismatched types. numbers compare by value
        static bool AreEqual(object? left, object? right)
        {
            if (IsNumber(left) && IsNumber(right))
            {
                // .ToDecimal and .ToDouble will throw if passed char
                if (left is char cLeft) left = (int)cLeft;
                if (right is char cRight) right = (int)cRight;

                if (left is float or double || right is float or double)
                    return Convert.ToDouble(left) == Convert.ToDouble(right);
                return Convert.ToDecimal(left) == Convert.ToDecimal(right);
            }

            return Equals(left, right);
        }

        try
        {
            return node.Operator switch
            {
                // integer arithmetic is checked: overflow is an error, not a silent wrap
                "+" => checked(left + right),
                "-" => checked(left - right),
                "*" => checked(left * right),
                "/" => Divide(left, right),
                "%" => left % right,
                // comparison
                "==" => AreEqual(left, right),
                "!=" => !AreEqual(left, right),
                "<"  => left < right,
                ">"  => left > right,
                "<=" => left <= right,
                ">=" => left >= right,
                _ => throw new FishboneRuntimeException($"Unknown binary operator: {node.Operator}")
            };
        }
        catch (OverflowException) when (left is int or long && right is int or long)
        {
            bool isLong = left is long || right is long;
            throw new FishboneRuntimeException(DescribeOverflow(node.Operator, isLong, $"(a as long) {node.Operator} b"));
        }
    }

    // typecodes Char..Decimal are char plus the number types. an enum reports its underlying
    // type, so it's excluded explicitly
    private static bool IsNumber(object? value) =>
        value is not null and not Enum
        && Type.GetTypeCode(value.GetType()) is >= TypeCode.Char and <= TypeCode.Decimal;

    // an int overflow points to long as the way out. long has no wider integer type
    private static string DescribeOverflow(string op, bool isLong, string example) => isLong
        ? $"Integer overflow in '{op}' (long). The result doesn't fit in a long."
        : $"Integer overflow in '{op}' (int). Use 'as long' for larger values, e.g. {example}.";

    // --------------------------------------------------------------------------------
    // casts
    // --------------------------------------------------------------------------------

    internal object? EvaluateCast(FishboneEnvironment env, CastNode node)
    {
        // plan: we'll first check if the target type is a primitive
        // type. if not, we'll check if it's a registered type or a
        // Type value. otherwise, throw

        //  ------------ resolving the target type ------------ //

        Type targetType;

        // note: types live in the environment as built-ins (so that
        // they can be used as constructors or casts), so we can look
        // them up through the environment normally. regardless,
        // we'll check primitive types first.

        // "int[]" resolves "int", then wraps it once per []
        var baseName = node.TypeName.TrimEnd('[', ']');
        var arrayDepth = (node.TypeName.Length - baseName.Length) / 2;

        if (ReservedTypes.PrimitiveTypeNames.TryGetValue(baseName, out var primitive))
            targetType = primitive;
        else if (env.TryGetValue(baseName, out var resolved) && resolved is RegisteredType registeredType)
            targetType = registeredType.Type;
        else if (resolved is Type type)
            targetType = type;
        else
            throw new FishboneRuntimeException($"Couldn't cast to '{node.TypeName}' since it's not a type.",
                                               node.Line,
                                               node.Column);

        for (int i = 0; i < arrayDepth; i++)
            targetType = targetType.MakeArrayType();

        //  --------------- converting the value --------------- //

        // at this point we have the targetType.
        // now let's evaluate the value that we'll try to cast
        var value = Evaluate(env, node.Value);

        // if the value is null or the value is already of targetType,
        // return the value as is. otherwise, we'll try to convert

        if (value is null || targetType.IsInstanceOfType(value))
            return value;

        if (TryConvertArgument(value, targetType, out var converted))
            return converted;

        //  ------------------ number casts ------------------ //
        //
        // the argument rules are strict, but an explicit cast can
        // lose information (2.7 as int is 2), so numbers get a second
        // try. works like a c# checked cast: truncates toward zero, and
        // returns null where checked c# would throw

        var conversionType = Nullable.GetUnderlyingType(targetType) ?? targetType;
        var valueCode = Type.GetTypeCode(value.GetType());
        var targetCode = Type.GetTypeCode(conversionType);

        // typecodes Char..Decimal are char plus the number types
        if (value is Enum || conversionType.IsEnum
            || valueCode is < TypeCode.Char or > TypeCode.Decimal
            || targetCode is < TypeCode.Char or > TypeCode.Decimal)
            return null;

        // Convert refuses some char conversions (like double to char),
        // but a char is a 16-bit unsigned number, so ushort works as
        // the middle step
        if (value is char c)
            value = (ushort)c;
        var castType = targetCode == TypeCode.Char ? typeof(ushort) : conversionType;

        // Char..UInt64 are the integer-like targets. truncate first so
        // ChangeType doesn't round
        if (targetCode <= TypeCode.UInt64)
        {
            value = value switch
            {
                double d => Math.Truncate(d),
                float f => Math.Truncate((double)f),
                decimal m => Math.Truncate(m),
                _ => value
            };
        }

        object cast;
        try
        {
            // out of range (and NaN or Infinity to an integer) throws
            cast = Convert.ChangeType(value, castType, CultureInfo.InvariantCulture);
        }
        catch (OverflowException)
        {
            return null;
        }

        return targetCode == TypeCode.Char ? (char)(ushort)cast : cast;
    }

    // --------------------------------------------------------------------------------
    // strings
    // --------------------------------------------------------------------------------

    internal object EvaluateInterpolatedString(FishboneEnvironment env, InterpolatedStringNode node)
    {
        var builder = new System.Text.StringBuilder();
        foreach (var part in node.Parts)
        {
            var value = Evaluate(env, part);
            builder.Append(value switch
            {
                null => string.Empty,
                string text => text,
                _ => Convert.ToString(value, CultureInfo.InvariantCulture)
            });
        }
        return builder.ToString();
    }

    // --------------------------------------------------------------------------------
    // control flow
    // --------------------------------------------------------------------------------

    // the debugger stops at statements, not at every expression inside them, so a call or
    // list spread over several lines is a single stop. a body without braces is a statement too
    private object ExecuteStatement(FishboneEnvironment env, AstNode statement)
    {
        _debugger.OnBeforeExecute(statement, env);
        return Evaluate(env, statement);
    }

    internal object EvaluateProgram(FishboneEnvironment env, ProgramNode node)
    {
        object lastValue = null!;
        foreach (var statement in node.Statements)
            lastValue = ExecuteStatement(env, statement);
        return lastValue;
    }

    internal object EvaluateBlock(FishboneEnvironment env, BlockNode node)
    {
        var blockEnv = new FishboneEnvironment(env);

        object lastValue = null!;

        foreach (var statement in node.Statements)
        {
            lastValue = ExecuteStatement(blockEnv, statement);
            if (_signal != ControlSignal.None)
                break;
        }

        return lastValue;
    }

    internal object EvaluateIf(FishboneEnvironment env, IfNode node)
    {
        if (IsTruthy(Evaluate(env, node.Condition)))
            return ExecuteStatement(env, node.ThenBranch);
        else if (node.ElseBranch != null)
            return ExecuteStatement(env, node.ElseBranch);

        return null!;
    }

    internal object EvaluateWhile(FishboneEnvironment env, WhileNode node)
    {
        object lastValue = null!;

        while (true)
        {
            // each check of the condition is a new arrival at the header
            _debugger.OnBeforeExecute(node, env);
            if (!IsTruthy(Evaluate(env, node.Condition)))
                break;

            lastValue = ExecuteStatement(env, node.Body);
            if (LeaveLoop())
                break;
        }

        return lastValue;
    }

    internal object EvaluateForeach(FishboneEnvironment env, ForeachNode node)
    {
        var iterable = Evaluate(env, node.Iterable);
        IEnumerable values = iterable switch
        {
            null => throw new FishboneRuntimeException("Cannot iterate over null."),
            IDictionary dictionary => dictionary.Keys,
            IEnumerable enumerable when enumerable is not string => enumerable,
            _ => throw new FishboneRuntimeException($"Object of type '{iterable.GetType().Name}' is not iterable.")
        };

        var loopEnv = new FishboneEnvironment(env);
        loopEnv.Declare(node.IteratorName, null!);
        object lastValue = null!;

        foreach (var value in values)
        {
            loopEnv.Assign(node.IteratorName, value!);

            // each iteration is a new arrival at the header, so the body's lines count as new
            // too, even when the body is a single line
            _debugger.OnBeforeExecute(node, loopEnv);
            lastValue = ExecuteStatement(loopEnv, node.Body);
            if (LeaveLoop())
                break;
        }

        return lastValue;
    }

    internal object EvaluateFor(FishboneEnvironment env, ForNode node)
    {
        var start = Evaluate(env, node.Start);
        var end = Evaluate(env, node.End);
        var step = node.Step is null ? null : Evaluate(env, node.Step);

        object?[] bounds = node.Step is null ? [start, end] : [start, end, step];
        if (!bounds.All(bound => IsNumber(bound) && bound is not char))
            throw new FishboneRuntimeException("For: start, end and step must be numbers.");

        // the loop variable is int when every bound is an int, long when they're all
        // integers, and double otherwise. integers count in decimal, so the value after the
        // last one can't overflow
        var allInts = bounds.All(bound => bound is int);
        var values = bounds.Any(bound => bound is float or double or decimal)
            ? Range(Convert.ToDouble(start), Convert.ToDouble(end), step is null ? null : Convert.ToDouble(step))
                .Select(value => (object)value)
            : Range(Convert.ToDecimal(start), Convert.ToDecimal(end), step is null ? null : Convert.ToDecimal(step))
                .Select(value => allInts ? (object)(int)value : (long)value);

        var loopEnv = new FishboneEnvironment(env);
        loopEnv.Declare(node.IteratorName, null!);
        object lastValue = null!;

        foreach (var value in values)
        {
            loopEnv.Assign(node.IteratorName, value);

            // see EvaluateForeach
            _debugger.OnBeforeExecute(node, loopEnv);
            lastValue = ExecuteStatement(loopEnv, node.Body);
            if (LeaveLoop())
                break;
        }

        return lastValue;
    }

    // runs after each pass of a loop body. break and continue belong to this loop, so they're
    // cleared here. a return belongs to the function around the loop, so it stays set and the
    // loop just stops
    private bool LeaveLoop()
    {
        switch (_signal)
        {
            case ControlSignal.Continue:
                _signal = ControlSignal.None;
                return false;
            case ControlSignal.Break:
                _signal = ControlSignal.None;
                return true;
            default:
                return _signal == ControlSignal.Return;
        }
    }

    // start, start + step, ... stopping before end. each value is start + k * step instead of
    // a running sum, so a fractional step like 0.1 doesn't drift. the step defaults to 1 or -1
    // toward end
    private static IEnumerable<T> Range<T>(T start, T end, T? step) where T : struct, INumber<T>
    {
        var by = step ?? T.CopySign(T.One, end - start);
        if (T.IsZero(by))
            throw new FishboneRuntimeException("For: step can't be zero.");
        if (start != end && T.Sign(by) != T.Sign(end - start))
            throw new FishboneRuntimeException($"For: step {by} moves away from end {end}, so the loop would never stop.");

        for (var k = T.Zero; ; k++)
        {
            var value = start + k * by;
            if (T.IsPositive(by) ? value >= end : value <= end)
                yield break;
            yield return value;
        }
    }

    internal object EvaluateReturn(FishboneEnvironment env, ReturnNode node)
    {
        // the value comes first, so a call inside it doesn't see this return as pending
        _returnValue = node.ReturnValue is null ? null : Evaluate(env, node.ReturnValue);
        _signal = ControlSignal.Return;
        return null!;
    }

    internal object EvaluateBreak(FishboneEnvironment env, BreakNode node)
    {
        _signal = ControlSignal.Break;
        return null!;
    }

    internal object EvaluateContinue(FishboneEnvironment env, ContinueNode node)
    {
        _signal = ControlSignal.Continue;
        return null!;
    }

    // a function owns its return, so it clears it here and hands back the value
    internal object? EvaluateFunctionBody(FishboneEnvironment env, BlockNode body)
    {
        EvaluateBlock(env, body);
        if (_signal != ControlSignal.Return)
            return null;

        object? value = _returnValue;
        _signal = ControlSignal.None;
        _returnValue = null;
        return value;
    }

    internal object EvaluateTry(FishboneEnvironment env, TryNode node)
    {
        if (node.FinallyBlock is null)
            return EvaluateTryAndCatch(env, node);

        object result = null!;
        ExceptionDispatchInfo? escaping = null;
        try
        {
            result = EvaluateTryAndCatch(env, node);
        }
        catch (Exception exception)
        {
            escaping = ExceptionDispatchInfo.Capture(exception);
        }

        // a return, break or continue from try or catch waits while finally runs. still set,
        // it would stop the finally block after its first statement
        var (signal, returnValue) = (_signal, _returnValue);
        _signal = ControlSignal.None;
        Evaluate(env, node.FinallyBlock);

        // one inside finally wins, over a pending one and over an escaping exception
        if (_signal != ControlSignal.None)
            return null!;

        (_signal, _returnValue) = (signal, returnValue);
        escaping?.Throw();
        return result;
    }

    private object EvaluateTryAndCatch(FishboneEnvironment env, TryNode node)
    {
        try
        {
            try
            {
                _tryDepth++;
                return Evaluate(env, node.TryBlock);
            }
            finally
            {
                _tryDepth--;
            }
        }
        catch (Exception exception) when (node.CatchBlock is not null && IsCatchableByScript(exception))
        {
            var catchEnv = new FishboneEnvironment(env);
            if (node.ExceptionName is not null)
                catchEnv.Declare(node.ExceptionName, UnwrapForScript(exception));

            _activeCatchExceptions.Push(exception);
            try
            {
                return Evaluate(catchEnv, node.CatchBlock);
            }
            finally
            {
                _activeCatchExceptions.Pop();
            }
        }
    }

    internal object EvaluateThrow(FishboneEnvironment env, ThrowNode node)
    {
        if (node.Value is null)
        {
            if (_activeCatchExceptions.Count == 0)
                throw new FishboneRuntimeException(
                    "A bare 'throw;' is only valid inside a catch block.", node.Line, node.Column);
            ExceptionDispatchInfo.Capture(_activeCatchExceptions.Peek()).Throw();
        }

        var value = Evaluate(env, node.Value!);
        if (value is Exception exception)
            throw exception;
        throw new FishboneScriptException(value, node.Line, node.Column);
    }

    // --------------------------------------------------------------------------------
    // functions and calls
    // --------------------------------------------------------------------------------

    internal object EvaluateFunctionDefinition(FishboneEnvironment env,  FunctionDefinitionNode node)
    {
        var function = new FishboneFunction(node, env);
        env.Declare(node.Name, function);
        return null!;
    }

    internal object EvaluateCallNode(FishboneEnvironment env, CallNode node)
    {
        var callee = Evaluate(env, node.Callee);
        // errors name what the script called, not the .net method behind it (Invoke, ReadImage)
        string? name = node.Callee switch
        {
            IdentifierNode identifier => identifier.Name,
            MemberAccessNode member when StartsAtNamespace(env, member) => DottedName(member),
            _ => null
        };
        return EvaluateCall(env, callee, node.Arguments, name);
    }

    // a.b.c where a is a namespace. only names and dots lead there, so it's never a call or an index
    private static bool StartsAtNamespace(FishboneEnvironment env, AstNode node) => node switch
    {
        IdentifierNode identifier => env.TryGetValue(identifier.Name, out var value) && value is FishboneNamespace,
        MemberAccessNode member => StartsAtNamespace(env, member.Target),
        _ => false
    };

    private static string DottedName(AstNode node) =>
        node is MemberAccessNode member ? $"{DottedName(member.Target)}.{member.MemberName}" : ((IdentifierNode)node).Name;

    internal object EvaluateCall(FishboneEnvironment env, object callee, IReadOnlyList<ArgumentNode> argumentNodes, string? name = null)
    {
        if (callee is FishboneFunction fishboneFunction)
        {
            if (argumentNodes.Count != fishboneFunction.Arity)
                throw new FishboneRuntimeException($"Expected {fishboneFunction.Arity} args but got {argumentNodes.Count}.");

            var evaluatedArgs = new List<object>();
            foreach (var argNode in argumentNodes)
            {
                if (argNode.Modifier != ArgumentModifier.None)
                    throw new FishboneRuntimeException($"'{argNode.Modifier.ToString().ToLowerInvariant()}' arguments are only supported when calling .NET methods.");

                evaluatedArgs.Add(Evaluate(env, argNode.Value));
            }

            return fishboneFunction.Call(this, evaluatedArgs);
        }

        if (callee is Delegate csharpDelegate)
            return InvokeDelegate(env, csharpDelegate, argumentNodes, name);

        if (callee is BoundMethod boundMethod)
            return InvokeBoundMethod(env, boundMethod, argumentNodes, name);

        if (callee is IManualCallable manualCallable)
            return InvokeManualCallable(env, manualCallable, argumentNodes);

        if (callee is RegisteredType registeredType)
            return InvokeConstructorOverload(env, registeredType, argumentNodes);

        if (callee is null)
            throw new FishboneRuntimeException("Cannot call null. Only functions and methods are callable.");

        throw new FishboneRuntimeException($"Object of type '{callee.GetType().Name}' is not callable.");
    }

    internal object InvokeBoundMethod(FishboneEnvironment env, BoundMethod boundMethod, IReadOnlyList<ArgumentNode> argumentNodes, string? name = null) =>
        InvokeBestOverload(env, boundMethod.Target, boundMethod.Methods, argumentNodes, name ?? boundMethod.Methods[0].Name);

    internal object InvokeReflectedCallable(FishboneEnvironment env, object? target, MethodInfo method, IReadOnlyList<ArgumentNode> argumentNodes) =>
        InvokeBestOverload(env, target, [method], argumentNodes, method.Name);

    // calls through the delegate's own Invoke, so it runs like a c# call: every handler of a
    // multicast delegate, and the bound target or closure it carries
    private object InvokeDelegate(FishboneEnvironment env, Delegate csharpDelegate, IReadOnlyList<ArgumentNode> argumentNodes, string? name)
    {
        var invoke = csharpDelegate.GetType().GetMethod("Invoke")!;

        // Invoke names its parameters arg, arg1, ... so errors use the names of the method
        // behind it. any extra parameters that method has (a bound first argument, a closure)
        // come first
        var count = ReflectionCache.GetParameters(invoke).Length;
        var inner = ReflectionCache.GetParameters(csharpDelegate.Method);
        var names = inner.Length >= count ? inner[^count..].Select(p => p.Name).ToArray() : null;

        return InvokeBestOverload(env, csharpDelegate, [invoke], argumentNodes, name ?? invoke.Name, names);
    }

    internal object InvokeConstructorOverload(FishboneEnvironment env, RegisteredType registeredType, IReadOnlyList<ArgumentNode> argumentNodes)
    {
        var constructors = ReflectionCache.GetConstructors(registeredType.Type);
        var type = registeredType.Type;
        // structs always have an empty constructor, but reflection doesn't list it
        if (type.IsValueType && !type.IsEnum && argumentNodes.Count == 0
            && !constructors.Any(c => c.GetParameters().Length == 0))
            return Activator.CreateInstance(type)!;
        if (constructors.Length == 0)
            throw new FishboneRuntimeException($"Type '{registeredType.Type.Name}' has no public constructor to call.");

        return InvokeBestOverload(env, target: null, constructors, argumentNodes, registeredType.Type.Name);
    }

    /// <summary>
    /// Invokes a host-supplied <see cref="IManualCallable"/>. Unlike the reflection path there is a
    /// single fixed signature, so no overload resolution is needed; arguments are bound positionally,
    /// converted through the same registered-converter logic as .NET calls, and out/ref results are
    /// written back via the shared <see cref="WriteBackByRefArguments"/> helper.
    /// </summary>
    internal object InvokeManualCallable(
        FishboneEnvironment env,
        IManualCallable callable,
        IReadOnlyList<ArgumentNode> argumentNodes)
    {
        var parameters = callable.Parameters;
        if (argumentNodes.Count != parameters.Count)
            throw new FishboneRuntimeException($"Expected {parameters.Count} argument(s) but got {argumentNodes.Count}.");

        var args = new object?[parameters.Count];
        var writeBacks = new List<(string Name, int Index, bool IsOut)>();

        for (int i = 0; i < parameters.Count; i++)
        {
            var parameter = parameters[i];
            var argument = argumentNodes[i];

            switch (parameter.Direction)
            {
                case ParameterDirection.Out:
                    if (argument.Modifier != ArgumentModifier.Out)
                        throw new FishboneRuntimeException($"Parameter '{parameter.Name}' is an out parameter; pass the argument with 'out'.");
                    if (argument.Value is not IdentifierNode outTarget)
                        throw new FishboneRuntimeException($"Out argument '{parameter.Name}' must be a variable.");
                    // an out parameter introduces or overwrites the variable; pass a default placeholder
                    args[i] = GetDefaultValue(parameter.Type);
                    writeBacks.Add((outTarget.Name, i, true));
                    break;

                case ParameterDirection.Ref:
                    if (argument.Modifier != ArgumentModifier.Ref)
                        throw new FishboneRuntimeException($"Parameter '{parameter.Name}' is a ref parameter; pass the argument with 'ref'.");
                    if (argument.Value is not IdentifierNode)
                        throw new FishboneRuntimeException($"Ref argument '{parameter.Name}' must be a variable.");
                    var refRaw = Evaluate(env, argument.Value);
                    if (ConvertArgument(refRaw, parameter.Type, out var refConverted) == ArgumentMatch.None)
                        throw new FishboneRuntimeException(DescribeConversionFailure(i, refRaw, parameter.Name, parameter.Type));
                    args[i] = refConverted;
                    writeBacks.Add((((IdentifierNode)argument.Value).Name, i, false));
                    break;

                default: // In
                    if (argument.Modifier != ArgumentModifier.None)
                        throw new FishboneRuntimeException($"Parameter '{parameter.Name}' is passed by value; remove '{argument.Modifier.ToString().ToLowerInvariant()}'.");
                    var raw = Evaluate(env, argument.Value);
                    if (ConvertArgument(raw, parameter.Type, out var converted) == ArgumentMatch.None)
                        throw new FishboneRuntimeException(DescribeConversionFailure(i, raw, parameter.Name, parameter.Type));
                    args[i] = converted;
                    break;
            }
        }

        object? result = callable.Invoke(args);
        WriteBackByRefArguments(env, args, writeBacks);
        return ApplyFromNetConverter(result)!;
    }

    private object InvokeMethod(
        FishboneEnvironment env,
        object? target,
        MethodInfo method,
        object?[] args,
        List<(string Name, int Index, bool IsOut)> writeBacks)
    {
        var delegateEnv = new FishboneEnvironment(env);
        OnFunctionEnter(method.Name, delegateEnv);
        try
        {
            // span overload is required, it is the only MethodInvoker.Invoke overload that
            // writes by-ref (out/ref) results back into the supplied argument buffer.
            var result = ReflectionCache.GetInvoker(method).Invoke(target, args.AsSpan());
            WriteBackByRefArguments(env, args, writeBacks);

            return ApplyFromNetConverter(result)!;
        }
        catch (TargetInvocationException ex)
        {
            throw ex.InnerException ?? ex;
        }
        finally
        {
            OnFunctionExit(method.Name);
        }
    }

    private object InvokeConstructor(
        FishboneEnvironment env,
        ConstructorInfo constructor,
        object?[] args,
        List<(string Name, int Index, bool IsOut)> writeBacks)
    {
        var typeName = constructor.DeclaringType?.Name ?? "constructor";
        OnFunctionEnter(typeName, new FishboneEnvironment(env));
        try
        {
            var instance = ReflectionCache.GetConstructorInvoker(constructor).Invoke(args.AsSpan());
            WriteBackByRefArguments(env, args, writeBacks);

            return instance!;
        }
        catch (TargetInvocationException ex)
        {
            throw ex.InnerException ?? ex;
        }
        finally
        {
            OnFunctionExit(typeName);
        }
    }

    // --------------------------------------------------------------------------------
    // overload resolution and arg conversion
    // --------------------------------------------------------------------------------

    /// <summary>
    /// Selects the best-matching overload from <paramref name="methods"/> and invokes it.
    /// Arguments are evaluated exactly once, then each candidate is scored by how well every
    /// argument matches its parameter. The highest total score wins.
    /// </summary>
    private object InvokeBestOverload(
        FishboneEnvironment env,
        object? target,
        IReadOnlyList<MethodBase> methods,
        IReadOnlyList<ArgumentNode> argumentNodes,
        string methodName,
        string?[]? parameterNames = null)
    {
        // evaluate every argument once. 'out' arguments are skipped: the receiving variable need
        // not exist yet (the call introduces it), so evaluating it would wrongly fail. 'ref' and
        // by-value arguments are read here, which is why 'ref' requires an already-defined variable.
        var rawArgs = new object?[argumentNodes.Count];
        for (int i = 0; i < argumentNodes.Count; i++)
            rawArgs[i] = argumentNodes[i].Modifier == ArgumentModifier.Out
                ? null
                : Evaluate(env, argumentNodes[i].Value);

        MethodBase? best = null;
        object?[]? bestArgs = null;
        List<(string Name, int Index, bool IsOut)>? bestWriteBacks = null;
        int bestScore = -1;
        int bestDefaultsUsed = int.MaxValue;
        bool ambiguous = false;
        string? deferredDiagnostic = null;

        foreach (var method in methods)
        {
            var parameters = ReflectionCache.GetParameters(method);
            if (!TryBindOverload(parameters, parameterNames, argumentNodes, rawArgs, methodName, out var args, out var writeBacks, out var score, out var defaultsUsed, out var diagnostic))
            {
                deferredDiagnostic ??= diagnostic;
                continue;
            }

            // higher score wins; on a tie the overload that relied on fewer defaults wins, so an
            // exact-arity overload is preferred over one that only matched by filling optionals
            bool isBetter = best is null
                || score > bestScore
                || (score == bestScore && defaultsUsed < bestDefaultsUsed);

            if (isBetter)
            {
                best = method;
                bestArgs = args;
                bestWriteBacks = writeBacks;
                bestScore = score;
                bestDefaultsUsed = defaultsUsed;
                ambiguous = false;
            }
            else if (score == bestScore && defaultsUsed == bestDefaultsUsed)
            {
                ambiguous = true;
            }
        }

        if (best is null)
        {
            if (deferredDiagnostic is not null)
                throw new FishboneRuntimeException(deferredDiagnostic);
            throw new FishboneRuntimeException($"No overload of '{methodName}' accepts {argumentNodes.Count} argument(s).");
        }

        if (ambiguous)
            throw new FishboneRuntimeException($"Call to '{methodName}' with {argumentNodes.Count} argument(s) is ambiguous between multiple overloads.");

        return best switch
        {
            ConstructorInfo constructor => InvokeConstructor(env, constructor, bestArgs!, bestWriteBacks!),
            MethodInfo method => InvokeMethod(env, target, method, bestArgs!, bestWriteBacks!),
            _ => throw new FishboneRuntimeException($"Cannot invoke member '{methodName}'.")
        };
    }

    /// <summary>
    /// Attempts to bind already-evaluated arguments to a single overload's parameters, producing
    /// the converted argument buffer, the out/ref write-back list, and a total match score.
    /// Returns false when the overload cannot accept the arguments. Does not evaluate argument
    /// expressions (that happens once in the caller) so it can be run against every candidate
    /// overload without repeating side effects.
    /// </summary>
    private bool TryBindOverload(
        ParameterInfo[] parameters,
        string?[]? parameterNames,
        IReadOnlyList<ArgumentNode> argumentNodes,
        object?[] rawArgs,
        string methodName,
        out object?[] args,
        out List<(string Name, int Index, bool IsOut)> writeBacks,
        out int score,
        out int defaultsUsed,
        out string? diagnostic)
    {
        args = new object?[parameters.Length];
        writeBacks = [];
        score = 0;
        defaultsUsed = 0;
        diagnostic = null;

        // too many arguments can never bind; too few can still bind if the unmatched trailing
        // parameters are optional (filled from their defaults below)
        if (argumentNodes.Count > parameters.Length)
            return false;

        for (int i = 0; i < parameters.Length; i++)
        {
            var parameter = parameters[i];
            var name = parameterNames?[i] ?? parameter.Name;

            // no argument was supplied for this parameter: accept the overload only if the parameter
            // is optional, supplying its default value. out/ref parameters are never optional
            if (i >= argumentNodes.Count)
            {
                if (!parameter.HasDefaultValue)
                {
                    diagnostic ??= $"No argument supplied for parameter '{name}', which has no default value.";
                    return false;
                }

                args[i] = parameter.DefaultValue;
                defaultsUsed++;
                continue;
            }

            var parameterType = parameter.ParameterType;
            var isByRef = parameterType.IsByRef;
            var targetType = isByRef
                ? parameterType.GetElementType()!
                : parameterType;
            var argument = argumentNodes[i];

            if (parameter.IsOut)
            {
                if (argument.Modifier != ArgumentModifier.Out)
                {
                    diagnostic = $"Parameter '{name}' is an out parameter; pass the argument with 'out'.";
                    return false;
                }

                if (argument.Value is not IdentifierNode outTarget)
                {
                    diagnostic = $"Out argument '{name}' must be a variable.";
                    return false;
                }

                args[i] = GetDefaultValue(targetType);
                writeBacks.Add((outTarget.Name, i, true));
                // an out parameter consumes no input value, so it does not bias overload scoring
                score += (int)ArgumentMatch.Exact;
                continue;
            }

            if (isByRef)
            {
                if (argument.Modifier != ArgumentModifier.Ref)
                {
                    diagnostic = $"Parameter '{name}' is a ref parameter; pass the argument with 'ref'.";
                    return false;
                }

                if (argument.Value is not IdentifierNode refTarget)
                {
                    diagnostic = $"Ref argument '{name}' must be a variable.";
                    return false;
                }

                var refMatch = ConvertArgument(rawArgs[i], targetType, out var refConverted);
                if (refMatch == ArgumentMatch.None)
                {
                    diagnostic ??= DescribeConversionFailure(i, rawArgs[i], name!, targetType, methodName);
                    return false;
                }

                score += (int)refMatch;
                args[i] = refConverted;
                writeBacks.Add((refTarget.Name, i, false));
                continue;
            }

            if (argument.Modifier != ArgumentModifier.None)
            {
                diagnostic = $"Parameter '{name}' is passed by value; remove '{argument.Modifier.ToString().ToLowerInvariant()}'.";
                return false;
            }

            var match = ConvertArgument(rawArgs[i], targetType, out var convertedArg);
            if (match == ArgumentMatch.None)
            {
                diagnostic ??= DescribeConversionFailure(i, rawArgs[i], name!, targetType, methodName);
                return false;
            }

            score += (int)match;
            args[i] = convertedArg;
        }

        return true;
    }

    // builds the diagnostic shown when an argument cannot be converted to its parameter type, like
    // "'count_obj' argument 1 ('objects') takes 'HObject', not 'Picture'." a callable built by
    // the host has no name to give
    private string DescribeConversionFailure(int index, object? rawArg, string parameterName, Type targetType, string? methodName = null)
    {
        var message = (methodName is null ? "Argument" : $"'{methodName}' argument") +
            $" {index + 1} ('{parameterName}') takes '{FormatTypeName(targetType)}', not '{FormatTypeName(rawArg?.GetType())}'";

        // a list going to a collection names the first element that doesn't fit
        if (rawArg is List<object?> list && GetCollectionElementType(targetType) is { } elementType)
        {
            var bad = list.FindIndex(element => !TryConvertArgument(element, elementType, out _));
            if (bad >= 0)
                message += $": element {bad + 1} is '{FormatTypeName(list[bad]?.GetType())}', not '{FormatTypeName(elementType)}'";
        }

        return message + ".";
    }

    // the T in T[], List<T>, IList<T>, ICollection<T>, IEnumerable<T> or IReadOnlyList<T>,
    // or null for any other type
    private static Type? GetCollectionElementType(Type type)
    {
        // single-dimension arrays only. int[,] isn't built from a list
        if (type.IsSZArray)
            return type.GetElementType();
        if (!type.IsGenericType)
            return null;

        var definition = type.GetGenericTypeDefinition();
        var isCollection = definition == typeof(List<>)
            || definition == typeof(IList<>)
            || definition == typeof(ICollection<>)
            || definition == typeof(IEnumerable<>)
            || definition == typeof(IReadOnlyList<>);
        return isCollection ? type.GetGenericArguments()[0] : null;
    }

    // List`1 -> List<Int32>
    private static string FormatTypeName(Type? type)
    {
        if (type is null)
            return "null";
        if (type.IsArray)
            return $"{FormatTypeName(type.GetElementType())}[{new string(',', type.GetArrayRank() - 1)}]";
        if (!type.IsGenericType)
            return type.Name;

        var tick = type.Name.IndexOf('`');
        var name = tick < 0 ? type.Name : type.Name[..tick];
        return $"{name}<{string.Join(", ", type.GetGenericArguments().Select(FormatTypeName))}>";
    }

    private void WriteBackByRefArguments(
        FishboneEnvironment env,
        object?[] args,
        List<(string Name, int Index, bool IsOut)> writeBacks)
    {
        foreach (var writeBack in writeBacks)
        {
            // an out/ref value crossing back into the script is normalized the same way a return
            // value is, so a registered type (e.g. a wrapped tuple) becomes a plain script value
            var value = ApplyFromNetConverter(args[writeBack.Index])!;

            // 'out' introduces the variable when it does not already exist; 'ref' (and an 'out'
            // that targets an existing variable) writes through to the existing binding
            if (writeBack.IsOut && !env.IsDefined(writeBack.Name))
                env.Declare(writeBack.Name, value);
            else
                env.Assign(writeBack.Name, value);
        }
    }

    private static object? GetDefaultValue(Type type)
    {
        // if the type is nullable (e.g. int?) return null as default
        if (Nullable.GetUnderlyingType(type) != null) return null;
        // CreateInstance will init to default value (if value type)
        return type.IsValueType ? Activator.CreateInstance(type) : null;
    }

    // this represents the score for how good an arg-to-param
    // conversion match is
    private enum ArgumentMatch
    {
        None = 0,
        Convertible = 1, // requires explicit conversion (Convert.ChangeType, enum-from-int)
        Assignable = 2,  // reference/interface assignable without conversion (e.g. int -> object)
        Exact = 3        // runtime type already matches the parameter type
    }

    private bool TryConvertArgument(object? rawArg, Type targetType, out object? convertedArg) =>
        ConvertArgument(rawArg, targetType, out convertedArg) != ArgumentMatch.None;

    // this method checks if the script value can go into a .NET
    // parameter. returns the score for how good the match is, and the
    // converted value
    private ArgumentMatch ConvertArgument(object? rawArg, Type targetType, out object? convertedArg)
    {
        // setup: get the underlying type if parameter is nullable
        // (int? -> int). GetUnderlyingType returns null for anything
        // that isn't nullable.
        var nullableType = Nullable.GetUnderlyingType(targetType);
        // the type to actually convert to. if param type isn't
        // nullable (nullableType is null), use targetType itself.
        var conversionType = nullableType ?? targetType;

        //  --------------- if the value is null --------------- //
        //
        // if the value is null, the method will pass it only if the
        // target parameter is a reference type or a nullable type.

        if (rawArg is null)
        {
            // note: passing targetType (instead of conversionType)
            // because conversionType is already nullable unwrapped
            convertedArg = GetDefaultValue(targetType);
            // so null will be assignable if its a reference type, or
            // if the parameter is nullable.
            var nullAccepted = !conversionType.IsValueType || nullableType is not null;
            return nullAccepted ? ArgumentMatch.Assignable : ArgumentMatch.None;
        }

        //  ------------------ if exact match ------------------ //
        //
        // if the value's runtime type is already the parameter type,
        // pass it through.

        var rawType = rawArg.GetType();
        if (rawType == targetType || rawType == conversionType)
        {
            convertedArg = rawArg;
            return ArgumentMatch.Exact;
        }

        //  ---------- assignable without conversion ---------- //
        //
        // if value can go into a variable of that type as is (like
        // subclasses, interfaces, object, etc).

        if (targetType.IsInstanceOfType(rawArg))
        {
            convertedArg = rawArg;
            return ArgumentMatch.Assignable;
        }

        //  ------------ host-registered converter ------------ //
        //
        // if the host registered a converter for this type (through
        // fishbone config), try to use it

        if (_typeConverters.TryGetValue(conversionType, out var converter))
        {
            try
            {
                convertedArg = converter.ToNet(rawArg);
                return ArgumentMatch.Convertible;
            }
            catch
            {
                convertedArg = null;
                return ArgumentMatch.None;
            }
        }

        //  ---------------------- enums ---------------------- //
        //
        // builds an enum type, using whole numbers to identify enum
        // element

        if (conversionType.IsEnum)
        {
            if (rawArg
                is int
                or long
                or short
                or byte
                or sbyte
                or uint
                or ulong
                or ushort)
            {
                convertedArg = Enum.ToObject(conversionType, rawArg);
                return ArgumentMatch.Convertible;
            }

            // don't let it fall through
            convertedArg = null;
            return ArgumentMatch.None;
        }

        //  --------------------- numbers --------------------- //
        //
        // a number only converts to another number, and only if it
        // fits: whole for integer targets, and in range for all.

        // typecodes SByte..Decimal are the number types, and
        // SByte..UInt64 the integer ones. an enum reports its
        // underlying type, so it's excluded explicitly
        var rawCode = Type.GetTypeCode(rawType);
        var targetCode = Type.GetTypeCode(conversionType);
        var rawIsNumber = !rawType.IsEnum && rawCode is >= TypeCode.SByte and <= TypeCode.Decimal;
        var targetIsNumber = targetCode is >= TypeCode.SByte and <= TypeCode.Decimal;

        if (rawIsNumber && targetIsNumber)
        {
            // NaN % 1 and Infinity % 1 are NaN, so they aren't whole either
            var isWhole = rawArg switch
            {
                double d => d % 1 == 0,
                float f => f % 1 == 0,
                decimal m => m % 1 == 0,
                _ => true
            };

            if (targetCode <= TypeCode.UInt64 && !isWhole)
            {
                convertedArg = null;
                return ArgumentMatch.None;
            }

            try
            {
                // the value is whole here if the target is an integer,
                // so ChangeType won't round. out of range throws
                convertedArg = Convert.ChangeType(rawArg, conversionType, CultureInfo.InvariantCulture);
            }
            catch (OverflowException)
            {
                convertedArg = null;
                return ArgumentMatch.None;
            }

            // a double too big for float becomes Infinity instead of throwing
            if (convertedArg is float result && float.IsInfinity(result))
            {
                convertedArg = null;
                return ArgumentMatch.None;
            }

            return ArgumentMatch.Convertible;
        }

        //  ------------- script list to collection ------------- //
        //
        // a script list going to T[], List<T>, IList<T>, etc. is
        // copied into a new collection, converting each element with
        // these same rules

        if (rawArg is List<object?> list && GetCollectionElementType(conversionType) is { } elementType)
        {
            var array = Array.CreateInstance(elementType, list.Count);
            for (int i = 0; i < list.Count; i++)
            {
                if (ConvertArgument(list[i], elementType, out var element) == ArgumentMatch.None)
                {
                    convertedArg = null;
                    return ArgumentMatch.None;
                }
                array.SetValue(element, i);
            }

            // the interfaces get a List<T>, since an array can't grow if .NET adds to it
            convertedArg = conversionType.IsArray
                ? array
                : Activator.CreateInstance(typeof(List<>).MakeGenericType(elementType), array);
            return ArgumentMatch.Convertible;
        }

        //  ----------------- nothing matched ----------------- //

        convertedArg = null;
        return ArgumentMatch.None;
    }

    // --------------------------------------------------------------------------------
    // collections
    // --------------------------------------------------------------------------------

    internal object EvaluateListNode(FishboneEnvironment env, ListNode node)
    {
        return node.Elements.Select(i => Evaluate(env, i)).ToList();
    }

    internal object EvaluateDictionaryNode(FishboneEnvironment env, DictionaryNode node)
    {
        Dictionary<object, object?> newDict = [];
        foreach (var item in node.Pairs)
            newDict.Add(Evaluate(env, item.Key), Evaluate(env, item.Value));
        return newDict;
    }

    // --------------------------------------------------------------------------------
    // indexing
    // --------------------------------------------------------------------------------

    internal object EvaluateIndexingNode(FishboneEnvironment env, IndexingNode node)
    {
        object? target = Evaluate(env, node.Target);
        object? index = Evaluate(env, node.Index);
        return GetIndexedValue(target, index);
    }

    private object GetIndexedValue(object? target, object? index)
    {
        if (target is null)
            throw new FishboneRuntimeException("Cannot index null.");

        PropertyInfo[] indexers = GetSingleParameterIndexers(target.GetType());
        foreach (PropertyInfo indexer in indexers)
        {
            if (!indexer.CanRead)
                continue;

            ParameterInfo indexParameter = indexer.GetIndexParameters()[0];
            if (!TryConvertArgument(index, indexParameter.ParameterType, out object? convertedIndex))
                continue;

            try
            {
                return indexer.GetValue(target, [convertedIndex])!;
            }
            catch (TargetInvocationException ex)
            {
                throw ex.InnerException ?? ex;
            }
        }

        if (target is IList list)
        {
            if (!TryConvertArgument(index, typeof(int), out object? convertedIndex))
                throw new FishboneRuntimeException($"Index for type '{target.GetType().Name}' must be compatible with Int32.");

            return list[(int)convertedIndex!]!;
        }

        if (target is IDictionary dictionary)
            return dictionary[index!]!;

        if (indexers.Any(indexer => !indexer.CanRead))
            throw new FishboneRuntimeException($"Indexer on type '{target.GetType().Name}' is write-only.");

        if (indexers.Length > 0)
            throw new FishboneRuntimeException($"No readable indexer on type '{target.GetType().Name}' accepts the supplied index.");

        throw new FishboneRuntimeException($"Object of type '{target.GetType().Name}' is not indexable.");
    }

    private void SetIndexedValue(object? target, object? index, object? value)
    {
        if (target is null)
            throw new FishboneRuntimeException("Cannot assign through an index on null.");

        PropertyInfo[] indexers = GetSingleParameterIndexers(target.GetType());
        bool compatibleReadOnlyIndexer = false;
        bool compatibleIndex = false;

        foreach (PropertyInfo indexer in indexers)
        {
            ParameterInfo indexParameter = indexer.GetIndexParameters()[0];
            if (!TryConvertArgument(index, indexParameter.ParameterType, out object? convertedIndex))
                continue;

            compatibleIndex = true;
            if (!indexer.CanWrite)
            {
                compatibleReadOnlyIndexer = true;
                continue;
            }

            if (!TryConvertArgument(value, indexer.PropertyType, out object? convertedValue))
                continue;

            try
            {
                indexer.SetValue(target, convertedValue, [convertedIndex]);
                return;
            }
            catch (TargetInvocationException ex)
            {
                throw ex.InnerException ?? ex;
            }
        }

        if (target is IList list)
        {
            if (!TryConvertArgument(index, typeof(int), out object? convertedIndex))
                throw new FishboneRuntimeException($"Index for type '{target.GetType().Name}' must be compatible with Int32.");

            object? convertedValue = value;
            Type? elementType = target.GetType().GetElementType();
            if (elementType is not null && !TryConvertArgument(value, elementType, out convertedValue))
                throw new FishboneRuntimeException($"Value is not compatible with element type '{elementType.Name}'.");

            list[(int)convertedIndex!] = convertedValue;
            return;
        }

        if (target is IDictionary dictionary)
        {
            dictionary[index!] = value;
            return;
        }

        if (compatibleReadOnlyIndexer)
            throw new FishboneRuntimeException($"Indexer on type '{target.GetType().Name}' is read-only.");

        if (compatibleIndex)
            throw new FishboneRuntimeException($"Value is not compatible with a writable indexer on type '{target.GetType().Name}'.");

        if (indexers.Length > 0)
            throw new FishboneRuntimeException($"No writable indexer on type '{target.GetType().Name}' accepts the supplied index.");

        throw new FishboneRuntimeException($"Object of type '{target.GetType().Name}' does not support indexed assignment.");
    }

    private static PropertyInfo[] GetSingleParameterIndexers(Type type) =>
        ReflectionCache.GetSingleParameterIndexers(type);

    // --------------------------------------------------------------------------------
    // member access
    // --------------------------------------------------------------------------------

    internal object EvaluateMemberAccessNode(FishboneEnvironment env,  MemberAccessNode node)
    {
        // a namespace isn't reflection, so it works even with member access disabled. anything
        // reached through it still isn't, which is why the flag is checked again below
        if (!_enableMemberAccess && !StartsAtNamespace(env, node.Target))
            throw new FishboneRuntimeException(
                $"Member access ('.{node.MemberName}') is disabled by the host configuration.");

        // we'll first get the target. the target can be an instance
        // object or a registered type

        var target = Evaluate(env, node.Target);
        if (target is null)
            throw new FishboneRuntimeException($"Cannot access member '{node.MemberName}' on null.");

        if (target is FishboneNamespace ns)
            return ns.Members.TryGetValue(node.MemberName, out var namespaceMember)
                ? namespaceMember
                : throw new FishboneRuntimeException($"Namespace '{ns.Name}' has no member '{node.MemberName}'.");

        if (!_enableMemberAccess)
            throw new FishboneRuntimeException(
                $"Member access ('.{node.MemberName}') is disabled by the host configuration.");

        // if the target is a registered type, we're either trying to
        // access a static member or enum value (also static)

        var isStatic = target is RegisteredType;
        var lookupType = target is RegisteredType registeredType ? registeredType.Type : target.GetType();
        var instance = isStatic ? null : target;

        var member = ReflectionCache.ResolveMember(lookupType, node.MemberName, isStatic);

        if (member.Property is not null)
            return member.Property.GetValue(instance)!;

        if (member.Field is not null)
            return member.Field.GetValue(instance)!;

        if (member.Methods is not null)
            return new BoundMethod(instance, member.Methods);

        throw new FishboneRuntimeException($"Type '{lookupType.Name}' does not have a public member named '{node.MemberName}'.");
    }

    // --------------------------------------------------------------------------------
    // misc
    // --------------------------------------------------------------------------------

    // cancellation must never be observable by a script catch
    private static bool IsCatchableByScript(Exception exception) =>
        exception is not OperationCanceledException;

    // a script catch binds the actual .NET exception, not the interpreter's location wrapper
    // (reflection's TargetInvocationException is peeled for the same reason)
    private static Exception UnwrapForScript(Exception exception)
    {
        while (exception is FishboneRuntimeException or TargetInvocationException
               && exception.InnerException is not null)
            exception = exception.InnerException;
        return exception;
    }

    internal bool IsTruthy(object? value) => value switch
    {
        null => false,
        bool b => b,
        int i => i != 0,
        long l => l != 0,
        double d => d != 0.0,
        string s => !string.IsNullOrEmpty(s),
        _ => true
    };

    /// <summary>
    /// Normalizes a value crossing back into the script: if its runtime type has a registered
    /// converter with a from-direction, applies it; otherwise returns the value unchanged so it
    /// remains an ordinary .NET object the script can interop with.
    /// </summary>
    private object? ApplyFromNetConverter(object? value)
    {
        if (value is not null
            && _typeConverters.TryGetValue(value.GetType(), out var converter)
            && converter.FromNet is not null)
            return converter.FromNet(value);
        return value;
    }
}