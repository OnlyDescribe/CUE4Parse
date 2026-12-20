using CUE4Parse.MappingsProvider;
using CUE4Parse.UE4.Assets;
using CUE4Parse.UE4.Assets.Exports;
using CUE4Parse.UE4.Assets.Objects;
using CUE4Parse.UE4.Assets.Readers;
using CUE4Parse.UE4.Kismet;
using CUE4Parse.UE4.Objects.Engine;
using CUE4Parse.UE4.Objects.UObject.BlueprintDecompiler;
using CUE4Parse.UE4.Objects.UObject.Editor;
using CUE4Parse.UE4.Versions;
using CUE4Parse.Utils;
using Newtonsoft.Json;

namespace CUE4Parse.UE4.Objects.UObject;

[SkipObjectRegistration]
public class UClass : UStruct
{
    
    /** Used to check if the class was cooked or not */
    public bool bCooked;

    /** Class flags; See EClassFlags for more information */
    public EClassFlags ClassFlags; // EClassFlags

    /** The required type for the outer of instances of this class */
    public FPackageIndex ClassWithin;

    /** This is the blueprint that caused the generation of this class, or null if it is a native compiled-in class */
    public FPackageIndex ClassGeneratedBy;

    /** Which Name.ini file to load Config variables out of */
    public FName ClassConfigName;

    /** The class default object; used for delta serialization and object initialization */
    public FPackageIndex ClassDefaultObject;

    /** Map of all functions by name contained in this class */
    public Dictionary<FName, FPackageIndex /*UFunction*/> FuncMap;

    /**
     * The list of interfaces which this class implements, along with the pointer property that is located at the offset of the interface's vtable.
     * If the interface class isn't native, the property will be null.
     */
    public FImplementedInterface[] Interfaces;

    public override void Deserialize(FAssetArchive Ar, long validPos)
    {
        base.Deserialize(Ar, validPos);

        if (Ar.Game == GAME_AWayOut) Ar.Position += 4;

        FuncMap = Ar.ReadMap(Ar.ReadFName, () => new FPackageIndex(Ar));
        ClassFlags = Ar.Read<EClassFlags>();

        if (Ar.Game is GAME_StarWarsJediFallenOrder or GAME_StarWarsJediSurvivor or GAME_AshesOfCreation) Ar.Position += 4;

        ClassWithin = new FPackageIndex(Ar);
        ClassConfigName = Ar.ReadFName();
        ClassGeneratedBy = new FPackageIndex(Ar);
        Interfaces = Ar.ReadArray(() => new FImplementedInterface(Ar));

        _ = Ar.ReadBoolean();
        _ = Ar.ReadFName();

        if (Ar.Ver >= EUnrealEngineObjectUE4Version.ADD_COOKED_TO_UCLASS)
        {
            bCooked = Ar.ReadBoolean();
        }

        ClassDefaultObject = new FPackageIndex(Ar);
        if (Ar.Game == GAME_Borderlands4) _ = Ar.ReadMap(Ar.Read<ulong>, Ar.Read<int>);
    }

    public Assets.Exports.UObject? ConstructObject(EObjectFlags flags)
    {
        var type = ObjectTypeRegistry.Get(Name);
        if (type is null && this is UBlueprintGeneratedClass && flags.HasFlag(EObjectFlags.RF_ClassDefaultObject))
        {
            type = typeof(Assets.Exports.UObject);
        }

        if (type != null)
        {
            try
            {
                var instance = Activator.CreateInstance(type);
                if (instance is Assets.Exports.UObject obj)
                {
                    return obj;
                }
                else
                {
                    Log.Warning("Class {Type} did have a valid constructor but does not inherit UObject", type);
                }
            }
            catch (Exception e)
            {
                Log.Warning(e, "Class {Type} could not be constructed", type);
            }
        }

        return null;
    }

    public string DecompileBlueprintToPseudo(UClassCookedMetaData? cookedMetaData = null, bool includeDefaultValues = true)
    {
        BlueprintDecompilerUtils.Mappings = this.Owner.Mappings;
        var derivedClass = BlueprintDecompilerUtils.GetClassWithPrefix(this);
        var baseClass = BlueprintDecompilerUtils.GetClassWithPrefix(SuperStruct.Load<UStruct>());
        var accessSpecifier = Flags.HasFlag(EObjectFlags.RF_Public) ? "public" : "private";

        var classDefaultObject = ClassDefaultObject.Load();
        bool emptyClass = Properties.Count == 0 && (ChildProperties?.Length ?? 0) == 0 && FuncMap.Count == 0 && (classDefaultObject?.Properties.Count ?? 0) == 0;

        var c = $"class {derivedClass} : {accessSpecifier} {baseClass}";
        if (emptyClass) return $"{c};";

        var stringBuilder = new CustomStringBuilder();
        stringBuilder.AppendLine(c);
        stringBuilder.OpenBlock();

        var distinct = new HashSet<string>();
        var variables = new Dictionary<string, EAccessMode>();

        var combined = includeDefaultValues
            ? Properties.Concat(classDefaultObject?.Properties ?? []).Concat(classDefaultObject?.SerializedSparseClassData?.Properties ?? [])
            : Enumerable.Empty<FPropertyTag>();
        foreach (var property in combined)
        {
            if (!distinct.Add(property.Name.Text)) continue;
            variables.TryAdd(property.GetCppVariable(), EAccessMode.Public); // should always be public
        }
        foreach (var childProperty in ChildProperties ?? [])
        {
            if (childProperty is not FProperty property || !distinct.Add(property.Name.Text))
                continue;

            var (variableValue, variableType) = BlueprintDecompilerUtils.GetPropertyType(property);
            if (variableType is null)
                continue;

            var value = !includeDefaultValues || variableValue is null ? string.Empty : $" = {variableValue}";
            variables.TryAdd($"{variableType} {property.Name.Text}{value};", property.GetAccessMode());
        }

        foreach (var group in variables.GroupBy(pair => pair.Value))
        {
            stringBuilder.DecreaseIndentation();
            stringBuilder.AppendLine(group.Key.ToString().ToLower() + ":");
            stringBuilder.IncreaseIndentation();

            foreach (var variable in group)
            {
                stringBuilder.AppendLine(variable.Key);
            }
        }

        var totalFuncMapCount = FuncMap.Count;
        if (totalFuncMapCount > 0) stringBuilder.AppendLine();

        var targets = new Dictionary<string, HashSet<int>>();
        void Mark(string name, int offset)
        {
            if (!targets.TryGetValue(name, out var offsets))
                targets.Add(name, offsets = []);
            offsets.Add(offset);
        }

        foreach (var value in FuncMap.Values)
        {
            if (!value.TryLoad(out var export) || export is not UFunction { ScriptBytecode: { } code } function)
                continue;
            foreach (var expression in code)
            {
                // Latent callbacks can live on project libraries, not just Engine.Delay.
                var parameters = expression switch
                {
                    EX_FinalFunction call => call.Parameters,
                    EX_VirtualFunction call => call.Parameters,
                    _ => null
                };
                if (parameters != null)
                {
                    foreach (var argument in parameters)
                    {
                        if (argument is EX_SkipOffsetConst direct)
                            Mark(function.Name, (int)direct.Value);
                        if (argument is EX_StructConst structure)
                            foreach (var field in structure.Properties.OfType<EX_SkipOffsetConst>())
                                Mark(function.Name, (int)field.Value);
                    }
                }

                switch (expression)
                {
                    case EX_Jump jump: // includes EX_JumpIfNot
                        Mark(function.Name, (int)jump.CodeOffset);
                        break;
                    case EX_PushExecutionFlow flow:
                        Mark(function.Name, (int)flow.PushingAddress);
                        break;
                    case EX_VirtualFunction { Parameters: [EX_IntConst entry] } call:
                        Mark(call.VirtualFunctionName.Text.Split('.').Last().Split('[')[0], entry.Value);
                        break;
                    case EX_LocalFinalFunction { Parameters: [EX_IntConst entry] } call:
                        Mark(call.StackNode.Name.Split('.').Last().Split('[')[0], entry.Value);
                        break;
                }
            }
        }

        var index = 1;
        foreach (var (key, value) in FuncMap)
        {
            if (!value.TryLoad(out var export) || export is not UFunction function)
                continue;

            var parametersList = new List<string>();

            var returnType = "void";
            foreach (var childProperty in function.ChildProperties ?? [])
            {
                if (childProperty is not FProperty property || !property.PropertyFlags.HasFlag(EPropertyFlags.Parm))
                    continue;

                var (_, variableType) = BlueprintDecompilerUtils.GetPropertyType(property);
                if (variableType is null)
                    continue;

                if (property.PropertyFlags.HasFlag(EPropertyFlags.ReturnParm))
                {
                    returnType = variableType;
                    continue;
                }

                parametersList.Add($"{variableType} {property.Name}");
            }

            foreach (var child in function.Children ?? [])
            {
                if (child?.Load() is not UProperty property || !property.PropertyFlags.HasFlag(EPropertyFlags.Parm))
                    continue;

                var (_, variableType) = BlueprintDecompilerUtils.GetPropertyType(property);
                if (variableType is null)
                    continue;

                if (property.PropertyFlags.HasFlag(EPropertyFlags.ReturnParm))
                {
                    returnType = variableType;
                    continue;
                }

                parametersList.Add($"{variableType} {property.Name}");
            }

            var functionStringBuilder = new CustomStringBuilder();
            if (cookedMetaData != null && cookedMetaData.FunctionsMetaData.TryGetValue(key.Text, out var editorData) && editorData != null)
            {
                if (editorData.Value.ObjectMetaData.ObjectMetaData.TryGetValue("Category", out var category) && category != null)
                {
                    functionStringBuilder.AppendLine($"// Category: {category}");
                }
                if (editorData.Value.ObjectMetaData.ObjectMetaData.TryGetValue("ToolTip", out var tooltip) && tooltip != null)
                {
                    functionStringBuilder.AppendLine(string.Join(Environment.NewLine, tooltip.Split(["\r\n", "\n", "\r"], StringSplitOptions.None).Select(line => $"// {line}")));
                }
                if (editorData.Value.ObjectMetaData.ObjectMetaData.TryGetValue("ModuleRelativePath", out var moduleRelativePath) && moduleRelativePath != null)
                {
                    functionStringBuilder.AppendLine($"// ModuleRelativePath: {moduleRelativePath}");
                }
            }

            var flags = $"({string.Join(", ", function.FunctionFlags.ToString().Split('|').Select(f => f.Trim().Replace("FUNC_", "")))})";
            var functionExpression = $"{function.GetAccessMode().ToString().ToLower()} {returnType} {key.Text}({string.Join(", ", parametersList)})";
            functionStringBuilder.AppendLine($"// {flags}");
            functionStringBuilder.AppendLine(functionExpression);
            functionStringBuilder.OpenBlock();

            if (function?.ScriptBytecode == null || function?.ScriptBytecode.Length == 0)
            {
                functionStringBuilder.AppendLine("// No Script Bytecode");
                functionStringBuilder.CloseBlock();
                stringBuilder.AppendLine(functionStringBuilder.ToString());
                index++;
                continue;
            }
            targets.TryGetValue(function.Name, out var jumpCodeOffsets);
            for (int i = 0; i < function.ScriptBytecode.Length; i++)
            {
                var kismetExpression = function.ScriptBytecode[i];
                if (kismetExpression is EX_Nothing or EX_NothingInt32 or EX_EndFunctionParms or EX_EndStructConst or EX_EndArray or EX_EndArrayConst or EX_EndSet or EX_EndMap or EX_EndMapConst or EX_EndSetConst or EX_EndOfScript)
                    continue;

                if (jumpCodeOffsets?.Contains(kismetExpression.StatementIndex) == true)
                    functionStringBuilder.AppendLine($"Label_{kismetExpression.StatementIndex}:");

                var expression = BlueprintDecompilerUtils.GetLineExpression(kismetExpression);

                if (!string.IsNullOrWhiteSpace(expression))
                {
                    var lineExpression = $"{expression};";

#if DEBUG
                    lineExpression += $" // {kismetExpression.GetType().Name}";
#endif

                    functionStringBuilder.AppendLine(lineExpression);

                    if (i + 1 < function.ScriptBytecode.Length && function.ScriptBytecode[i + 1] is not EX_EndOfScript)
                    {
                        functionStringBuilder.AppendLine();
                    }
                }
            }
            functionStringBuilder.CloseBlock();

            stringBuilder.AppendLine(functionStringBuilder.ToString());
            if (index < totalFuncMapCount) stringBuilder.AppendLine();

            index++;
        }

        stringBuilder.CloseBlock("};");
        return stringBuilder.ToString();
    }

    protected internal override void WriteJson(JsonWriter writer, JsonSerializer serializer)
    {
        base.WriteJson(writer, serializer);

        if (FuncMap is { Count: > 0 })
        {
            writer.WritePropertyName("FuncMap");
            serializer.Serialize(writer, FuncMap);
        }

        if (ClassFlags != EClassFlags.CLASS_None)
        {
            writer.WritePropertyName("ClassFlags");
            writer.WriteValue(ClassFlags.ToStringBitfield());
        }

        if (ClassWithin is { IsNull: false })
        {
            writer.WritePropertyName("ClassWithin");
            serializer.Serialize(writer, ClassWithin);
        }

        if (!ClassConfigName.IsNone)
        {
            writer.WritePropertyName("ClassConfigName");
            serializer.Serialize(writer, ClassConfigName);
        }

        if (ClassGeneratedBy is { IsNull: false })
        {
            writer.WritePropertyName("ClassGeneratedBy");
            serializer.Serialize(writer, ClassGeneratedBy);
        }

        if (Interfaces is { Length: > 0 })
        {
            writer.WritePropertyName("Interfaces");
            serializer.Serialize(writer, Interfaces);
        }

        if (bCooked)
        {
            writer.WritePropertyName("bCooked");
            writer.WriteValue(bCooked);
        }

        if (ClassDefaultObject is { IsNull: false })
        {
            writer.WritePropertyName("ClassDefaultObject");
            serializer.Serialize(writer, ClassDefaultObject);
        }
    }

    public class FImplementedInterface
    {
        /** the interface class */
        public FPackageIndex Class;

        /** the pointer property that is located at the offset of the interface's vtable */
        public FPackageIndex? PointerProperty;

        /** the pointer offset of the interface's vtable */
        public int? PointerOffset;

        /** whether this interface has been implemented via K2 */
        public bool bImplementedByK2;

        public FImplementedInterface(FAssetArchive Ar)
        {
            Class = new FPackageIndex(Ar);
            if (Ar.Ver < EUnrealEngineObjectUE4Version.NO_INTERFACE_PROPERTY)
            {
                PointerProperty = new FPackageIndex(Ar);
            }
            else
            {
                PointerOffset = Ar.Read<int>();
            }
            bImplementedByK2 = Ar.ReadBoolean();
        }
    }
}

public enum EAccessMode : byte
{
    Public,
    Protected,
    Private,
}
