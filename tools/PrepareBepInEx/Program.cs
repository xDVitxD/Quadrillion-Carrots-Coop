using AssetRipper.Primitives;
using Cpp2IL.Core;
using Cpp2IL.Core.Api;
using Cpp2IL.Core.InstructionSets;
using Cpp2IL.Core.OutputFormats;
using Cpp2IL.Core.ProcessingLayers;
using Il2CppInterop.Generator;
using Il2CppInterop.Generator.Runners;
using LibCpp2IL;
using Mono.Cecil;
using Mono.Cecil.Cil;

if (args.Length is not (1 or 3))
    throw new ArgumentException("Supply the BepInEx/core directory from build 793, optionally followed by the game and Unity base libraries directories.");

var core = args[0];
var loaderPath = Path.Combine(core, "BepInEx.Unity.IL2CPP.dll");
using var loader = ModuleDefinition.ReadModule(loaderPath, new ReaderParameters { InMemory = true });
using var runtime = ModuleDefinition.ReadModule(Path.Combine(AppContext.BaseDirectory, "Il2CppInterop.Runtime.dll"));
var manager = loader.GetType("BepInEx.Unity.IL2CPP.Il2CppInteropManager");
var setter = runtime.GetType("Il2CppInterop.Runtime.Startup.RuntimeConfiguration")
    .Properties.Single(property => property.Name == "UnityVersion").SetMethod;
var initialize = manager.Methods.Single(method => method.Name == "Initialize");
var il = initialize.Body.GetILProcessor();
var call = initialize.Body.Instructions.Single(instruction => instruction.Operand is MethodReference method &&
    method.Name == setter.Name && method.DeclaringType.FullName == setter.DeclaringType.FullName);

if (((MethodReference)call.Operand).Parameters[0].ParameterType.FullName == "System.Version")
{
    // Build 793 loads the three components of its UnityVersion local to create a System.Version.
    // Runtime 1.6 accepts the original UnityVersion (including the release suffix).
    var instructions = initialize.Body.Instructions;
    var start = instructions.IndexOf(call) - 7;
    if (start < 0 || instructions[start].Operand is not VariableDefinition version ||
        version.VariableType.FullName != setter.Parameters[0].ParameterType.FullName ||
        call.Previous.Operand is not MethodReference constructor || constructor.DeclaringType.FullName != "System.Version")
        throw new InvalidOperationException("Unexpected BepInEx Initialize method. Use build 793.");

    instructions[start].OpCode = OpCodes.Ldloc;
    for (var index = 0; index < 6; index++)
        il.Remove(instructions[start + 1]);

    // Preserve the runtime assembly reference already used by all other loader methods.
    var oldSetter = (MethodReference)call.Operand;
    oldSetter.Parameters[0].ParameterType = version.VariableType;
    var temporary = loaderPath + ".tmp";
    loader.Write(temporary);
    File.Move(temporary, loaderPath, overwrite: true);
}

// Keep the HarmonyX, MonoMod and Cecil versions that ship with BepInEx 793.
foreach (var name in new[]
{
    "AsmResolver", "AsmResolver.DotNet", "AsmResolver.PE", "AsmResolver.PE.File",
    "AssetRipper.CIL", "AssetRipper.Primitives", "Cpp2IL.Core", "Disarm", "Gee.External.Capstone",
    "Iced", "Il2CppInterop.Common", "Il2CppInterop.Generator", "Il2CppInterop.HarmonySupport",
    "Il2CppInterop.Runtime", "LibCpp2IL", "MonoMod.Backports", "MonoMod.ILHelpers",
    "StableNameDotNet", "TerraFX.Interop.Windows", "WasmDisassembler"
})
{
    var fileName = name + ".dll";
    File.Copy(Path.Combine(AppContext.BaseDirectory, fileName), Path.Combine(core, fileName), overwrite: true);
}

if (args.Length == 1)
    return;

var gameAssembly = Path.Combine(args[1], "GameAssembly.dll");
var metadata = Path.Combine(args[1], "Quadrillion_Carrots_Data", "il2cpp_data", "Metadata", "global-metadata.dat");
InstructionSetRegistry.RegisterInstructionSet<X86InstructionSet>(DefaultInstructionSets.X86_64);
LibCpp2IlBinaryRegistry.RegisterBuiltInBinarySupport();
Console.WriteLine("Reading Unity 6000.6.7f1 game metadata...");
Cpp2IlApi.InitializeLibCpp2Il(gameAssembly, metadata, UnityVersion.Parse("6000.6.7f1"), false);
var game = Cpp2IlApi.CurrentAppContext!;
var layers = new List<Cpp2IlProcessingLayer> { new AttributeInjectorProcessingLayer() };
foreach (var layer in layers)
    layer.PreProcess(game, layers);
foreach (var layer in layers)
    layer.Process(game);

var options = new GeneratorOptions
{
    Source = new AsmResolverDllOutputFormatDefault().BuildAssemblies(game),
    OutputDir = Path.GetFullPath(Path.Combine(core, "..", "interop")),
    UnityBaseLibsDir = args[2]
};
Console.WriteLine("Generating BepInEx interop assemblies...");
Il2CppInteropGenerator.Create(options).AddInteropAssemblyGenerator().Run();
