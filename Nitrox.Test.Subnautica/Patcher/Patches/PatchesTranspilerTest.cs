using System.Reflection.Emit;
using HarmonyLib;
using NitroxPatcher.Patches;
using VerifyMSTest;

namespace Nitrox.Test.Subnautica.Patcher.Patches;

[TestClass]
public class PatchesTranspilerTest : VerifyBase
{
    private static readonly ModuleBuilder PatchTestModule;
    private static int DynamicTypeCounter;

    static PatchesTranspilerTest()
    {
        AssemblyName asmName = new() { Name = "PatchTestAssembly" };
        PersistedAssemblyBuilder asmBuilder = new(asmName, typeof(object).Assembly);
        PatchTestModule = asmBuilder.DefineDynamicModule(asmName.Name);
    }

    public static IEnumerable<object[]> TranspilerPatchClasses =>
        GetAllTranspilerPatchTypes().Select(type => new object[] { type });

    public static string GetTestDisplayName(MethodInfo _, object[] data) =>
        ((Type)data[0]).Name;

    [TestMethod]
    public void TranspilerPatchDiscoveryFindsPatches()
    {
        Type[] patches = GetAllTranspilerPatchTypes();
        patches.Should().NotBeEmpty();
    }

    [TestMethod]
    public void NoOrphanedTranspilerSnapshots()
    {
        string snapshotsDir = Path.Combine(
            Path.GetDirectoryName(GetSourceFilePath())!,
            "Snapshots");

        if (!Directory.Exists(snapshotsDir))
        {
            return;
        }

        HashSet<string> expectedNames = GetAllTranspilerPatchTypes()
            .Select(type => type.Name)
            .ToHashSet(StringComparer.Ordinal);

        string[] orphaned = Directory.EnumerateFiles(snapshotsDir, "*.verified.txt")
            .Select(path => Path.GetFileName(path)[..^".verified.txt".Length])
            .Where(name => !expectedNames.Contains(name))
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();

        orphaned.Should().BeEmpty("every transpiler snapshot should correspond to an existing transpiler patch class");
    }

    [TestMethod]
    [DynamicData(nameof(TranspilerPatchClasses), DynamicDataDisplayName = nameof(GetTestDisplayName))]
    public async Task TranspilerMatchesVerifiedIlDiff(Type patchClassType)
    {
        MethodInfo transpilerMethod = patchClassType.GetMethod("Transpiler");
        transpilerMethod.Should().NotBeNull($"expected a Transpiler method inside {patchClassType.Name}");

        FieldInfo[] targetMethodInfos = patchClassType.GetRuntimeFields()
                                                      .Where(x => x.Name.Replace("_", "").StartsWith("targetMethod", StringComparison.OrdinalIgnoreCase))
                                                      .OrderBy(fieldInfo => fieldInfo.Name, StringComparer.Ordinal)
                                                      .ToArray();

        targetMethodInfos.Should().NotBeEmpty($"expected a TARGET_METHOD or targetMethod field inside {patchClassType.Name}");

        List<string> targetDiffs = new(targetMethodInfos.Length);
        foreach (FieldInfo field in targetMethodInfos)
        {
            MethodInfo targetMethod = field.GetValue(null) as MethodInfo;
            targetMethod.Should().NotBeNull($"field {patchClassType.Name}.{field.Name} did not resolve to a MethodInfo");

            string diff = RunTranspilerAndFormatDiff(patchClassType, targetMethod, transpilerMethod);
            targetDiffs.Add(diff);
        }

        string combinedDiff = string.Join("\n\n---\n\n", targetDiffs);
        await Verify(combinedDiff)
            .UseDirectory("Snapshots")
            .UseFileName(patchClassType.Name);
    }

    private static string RunTranspilerAndFormatDiff(Type patchClassType, MethodInfo targetMethod, MethodInfo transpilerMethod)
    {
        ILGenerator generator = CreateILGenerator(targetMethod, patchClassType);
        List<CodeInstruction> originalIl = PatchProcessor.GetOriginalInstructions(targetMethod, generator);
        // Pattern matching and CodeMatcher mutate CodeInstruction instances in place, so snapshot the original IL first.
        List<CodeInstruction> originalIlCopy = originalIl.Clone();

        List<object> injectionParameters = [];
        foreach (ParameterInfo parameterInfo in transpilerMethod.GetParameters())
        {
            if (parameterInfo.ParameterType == typeof(MethodBase))
            {
                injectionParameters.Add(targetMethod);
            }
            else if (parameterInfo.ParameterType == typeof(IEnumerable<CodeInstruction>))
            {
                injectionParameters.Add(originalIl);
            }
            else if (parameterInfo.ParameterType == typeof(ILGenerator))
            {
                injectionParameters.Add(generator);
            }
            else
            {
                Assert.Fail($"Unexpected parameter type: {parameterInfo.ParameterType} inside Transpiler method of {patchClassType.Name}");
            }
        }

        List<CodeInstruction> transformedIl = (transpilerMethod.Invoke(null, injectionParameters.ToArray()) as IEnumerable<CodeInstruction>)?.ToList();

        transformedIl.Should().NotBeNullOrEmpty($"calling {patchClassType.Name}.Transpiler() returned null or an empty instruction list");
        IlDiffFormatter.HasDifferences(originalIlCopy, transformedIl)
                       .Should().BeTrue($"the transpiler patch of {patchClassType.Name} did not change the IL of {targetMethod.DeclaringType?.Name}.{targetMethod.Name}");

        return IlDiffFormatter.FormatMethodDiff(targetMethod, originalIlCopy, transformedIl);
    }

    private static Type[] GetAllTranspilerPatchTypes() =>
        typeof(NitroxPatcher.Main).Assembly.GetTypes()
            .Where(p => typeof(NitroxPatch).IsAssignableFrom(p) && p.IsClass && p.GetMethod("Transpiler") != null)
            .OrderBy(p => p.Name, StringComparer.Ordinal)
            .ToArray();

    // PersistedAssemblyBuilder is required so ILGenerator.DeclareLocal / LocalBuilder.SetLocalSymInfo work.
    private static ILGenerator CreateILGenerator(MethodInfo method, Type generatingType)
    {
        int id = Interlocked.Increment(ref DynamicTypeCounter);
        TypeBuilder typeBuilder = PatchTestModule.DefineType($"{generatingType.Name}_{method.Name}_{id}_PatchTestType", TypeAttributes.Public);
        return typeBuilder.DefineMethod(method.Name, MethodAttributes.Public, method.ReturnType, method.GetParameters().Types()).GetILGenerator();
    }

    private static string GetSourceFilePath([System.Runtime.CompilerServices.CallerFilePath] string path = "") => path;
}
