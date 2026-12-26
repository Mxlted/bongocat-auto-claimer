using Mono.Cecil;
using Mono.Cecil.Cil;
using Mono.Cecil.Rocks;

namespace PatchStudio;

internal enum PatchState
{
    /// <summary>No auto-claim code is present.</summary>
    Clean,
    /// <summary>A patch from another release is present. It can be replaced or removed.</summary>
    Outdated,
    /// <summary>The patch matches, instruction for instruction, what this release would write.</summary>
    Current
}

internal sealed record Inspection(Guid BuildId, PatchState State, ClaimOptions? Options)
{
    public bool Patched => State != PatchState.Clean;
}

/// <summary>
/// Reads and writes the auto-claim code inside the game's Assembly-CSharp.dll, entirely in memory.
/// Shop.Awake() calls an injected AutoClaimStart(), which schedules an injected AutoClaimTick().
/// </summary>
internal static class AutoClaimPatch
{
    private const string TickName = "AutoClaimTick", StartName = "AutoClaimStart";

    public static Inspection Inspect(byte[] image)
    {
        using var module = Read(image, null);
        var game = new GameCode(module);
        var (state, options) = Identify(game);
        return new(module.Mvid, state, options);
    }

    /// <param name="folders">Folders searched for the assemblies the game DLL references.</param>
    public static byte[] Apply(byte[] image, ClaimOptions options, IEnumerable<string> folders)
    {
        if (!options.IsValid) throw new ArgumentException("The claim settings are outside the supported range.");
        var output = Rewrite(image, folders, game =>
        {
            Strip(game);
            Inject(game, options);
        });
        var result = Inspect(output);
        if (result.State != PatchState.Current || result.Options != options) throw new InvalidDataException("The patched DLL failed verification.");
        return output;
    }

    public static byte[] Remove(byte[] image, IEnumerable<string> folders)
    {
        var output = Rewrite(image, folders, Strip);
        if (Inspect(output).Patched) throw new InvalidDataException("The patch could not be removed completely.");
        return output;
    }

    private static ModuleDefinition Read(byte[] image, IAssemblyResolver? resolver) =>
        ModuleDefinition.ReadModule(new MemoryStream(image, writable: false), new ReaderParameters { AssemblyResolver = resolver });

    private static byte[] Rewrite(byte[] image, IEnumerable<string> folders, Action<GameCode> change)
    {
        using var resolver = new FolderResolver(folders);
        using var module = Read(image, resolver);
        var build = module.Mvid;
        var game = new GameCode(module);
        Identify(game); // Refuses partial or foreign modifications before anything is changed.
        change(game);
        using var output = new MemoryStream(image.Length + 4096);
        module.Write(output);
        var bytes = output.ToArray();
        if (Inspect(bytes).BuildId != build) throw new InvalidDataException("The rewritten DLL lost its build identity.");
        return bytes;
    }

    private static (PatchState, ClaimOptions?) Identify(GameCode game)
    {
        var tick = game.Injected(TickName);
        var start = game.Injected(StartName);
        var exits = game.Exits();
        var hooks = exits.Count(exit => HookBefore(exit, game) is not null);
        var legacy = exits.Select(exit => LegacyScheduleBefore(exit, game)).OfType<Instruction[]>().ToArray();

        if (tick is null && start is null && hooks == 0 && legacy.Length == 0 && !game.Awake.Body.Instructions.Any(MentionsTick))
            return (PatchState.Clean, null);
        if (tick is not null && start is null && hooks == 0 && legacy.Length == exits.Count)
        {
            float Seconds(int index) => (float)legacy[0][index].Operand;
            return (PatchState.Outdated, ClaimOptions.FromTimings(Seconds(8), Seconds(7), Seconds(5)));
        }
        if (tick is not null && start is not null && legacy.Length == 0 && hooks == exits.Count)
        {
            var options = ReadOptions(start, tick);
            var current = options is { IsValid: true } && Same(start.Body, BuildStart(game, options)) && Same(tick.Body, BuildTick(game, options));
            return (current ? PatchState.Current : PatchState.Outdated, options is { IsValid: true } ? options : null);
        }
        throw new InvalidDataException("This DLL contains a partial or unrecognized auto-claim patch. Verify the game files in Steam, then patch again.");

        static bool MentionsTick(Instruction code) => code.Operand is TickName;
    }

    private static void Inject(GameCode game, ClaimOptions options)
    {
        const MethodAttributes attributes = MethodAttributes.Private | MethodAttributes.HideBySig;
        var tick = new MethodDefinition(TickName, attributes, game.Module.TypeSystem.Void);
        var start = new MethodDefinition(StartName, attributes, game.Module.TypeSystem.Void);
        game.Shop.Methods.Add(tick);
        game.Shop.Methods.Add(start);
        tick.Body = BuildTick(game, options, tick);
        start.Body = BuildStart(game, options, start);

        // Long branches while editing: Cecil does not widen a short branch that no longer reaches its target.
        var body = game.Awake.Body;
        body.SimplifyMacros();
        var il = body.GetILProcessor();
        foreach (var exit in game.Exits())
        {
            var first = il.Create(OpCodes.Ldarg, body.ThisParameter);
            il.InsertBefore(exit, first);
            il.InsertBefore(exit, il.Create(OpCodes.Call, start));
            Retarget(body, exit, first);
        }
        body.OptimizeMacros();
    }

    private static void Strip(GameCode game)
    {
        var body = game.Awake.Body;
        foreach (var exit in game.Exits())
        {
            if ((HookBefore(exit, game) ?? LegacyScheduleBefore(exit, game)) is not { } injected) continue;
            Retarget(body, injected[0], exit);
            foreach (var instruction in injected) body.Instructions.Remove(instruction);
        }
        foreach (var method in new[] { game.Injected(TickName), game.Injected(StartName) })
            if (method is not null) game.Shop.Methods.Remove(method);
    }

    private static void Retarget(MethodBody body, Instruction from, Instruction to)
    {
        foreach (var instruction in body.Instructions)
        {
            if (instruction.Operand == from) instruction.Operand = to;
            else if (instruction.Operand is Instruction[] targets)
                for (var i = 0; i < targets.Length; i++) if (targets[i] == from) targets[i] = to;
        }
        foreach (var handler in body.ExceptionHandlers)
        {
            if (handler.TryEnd == from) handler.TryEnd = to;
            if (handler.HandlerEnd == from) handler.HandlerEnd = to;
        }
    }

    // private void AutoClaimStart()
    // {
    //     if (!_isEmoteShop) { if (normal) InvokeRepeating("AutoClaimTick", normalDelay, interval); }
    //     else if (emote) InvokeRepeating("AutoClaimTick", emoteDelay, interval);
    // }
    private static MethodBody BuildStart(GameCode game, ClaimOptions options, MethodDefinition? owner = null)
    {
        var body = NewBody(game, owner);
        var il = body.GetILProcessor();
        var end = il.Create(OpCodes.Ret);
        var emote = il.Create(OpCodes.Ldc_I4, options.Emote ? 1 : 0);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, game.IsEmoteShop);
        il.Emit(OpCodes.Brtrue_S, emote);
        il.Emit(OpCodes.Ldc_I4, options.Normal ? 1 : 0);
        Schedule(options.NormalDelay);
        il.Emit(OpCodes.Ret);
        il.Append(emote);
        Schedule(options.EmoteDelay);
        il.Append(end);
        return body;

        void Schedule(float delay)
        {
            il.Emit(OpCodes.Brfalse_S, end);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldstr, TickName);
            il.Emit(OpCodes.Ldc_R4, delay);
            il.Emit(OpCodes.Ldc_R4, options.Interval);
            il.Emit(OpCodes.Call, game.InvokeRepeating);
        }
    }

    // private void AutoClaimTick()
    // {
    //     if (ChestIsReady && !_openingChest && _shopItem.CanBuy() && Pets.Instance.CanSpendPets(_shopItem.Price + reserve))
    //         _shopItem.Buy();
    // }
    private static MethodBody BuildTick(GameCode game, ClaimOptions options, MethodDefinition? owner = null)
    {
        var body = NewBody(game, owner);
        var il = body.GetILProcessor();
        var end = il.Create(OpCodes.Ret);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, game.ChestIsReady);
        il.Emit(OpCodes.Brfalse_S, end);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, game.OpeningChest);
        il.Emit(OpCodes.Brtrue_S, end);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, game.Item);
        il.Emit(OpCodes.Callvirt, game.CanBuy);
        il.Emit(OpCodes.Brfalse_S, end);
        il.Emit(OpCodes.Ldsfld, game.PetsInstance);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, game.Item);
        il.Emit(OpCodes.Ldfld, game.Price);
        il.Emit(OpCodes.Ldc_I4, options.Reserve);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Callvirt, game.CanSpendPets);
        il.Emit(OpCodes.Brfalse_S, end);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, game.Item);
        il.Emit(OpCodes.Callvirt, game.Buy);
        il.Append(end);
        return body;
    }

    private static MethodBody NewBody(GameCode game, MethodDefinition? owner) =>
        new(owner ?? new MethodDefinition("Expected", MethodAttributes.Private, game.Module.TypeSystem.Void) { DeclaringType = null });

    /// <summary>Reads the constants back from the fixed layout above. Callers then compare the whole body.</summary>
    private static ClaimOptions? ReadOptions(MethodDefinition start, MethodDefinition tick)
    {
        if (!start.HasBody || !tick.HasBody) return null;
        T[] Constants<T>(MethodDefinition method, Code code) =>
            method.Body.Instructions.Where(i => i.OpCode.Code == code).Select(i => (T)i.Operand).ToArray();
        return Constants<int>(start, Code.Ldc_I4) is [var normal, var emote]
            && Constants<float>(start, Code.Ldc_R4) is [var normalDelay, var interval, var emoteDelay, _]
            && Constants<int>(tick, Code.Ldc_I4) is [var reserve]
            ? new(interval, normal == 1, normalDelay, emote == 1, emoteDelay, reserve) : null;
    }

    private static bool Same(MethodBody actual, MethodBody expected)
    {
        if (actual.HasVariables || actual.HasExceptionHandlers || actual.Instructions.Count != expected.Instructions.Count) return false;
        return actual.Instructions.Zip(expected.Instructions).All(pair =>
        {
            var (a, b) = pair;
            if (a.OpCode.Code != b.OpCode.Code) return false;
            return (a.Operand, b.Operand) switch
            {
                (Instruction x, Instruction y) => actual.Instructions.IndexOf(x) == expected.Instructions.IndexOf(y),
                (MemberReference x, MemberReference y) => x.FullName == y.FullName,
                var (x, y) => Equals(x, y)
            };
        });
    }

    private static Instruction[]? HookBefore(Instruction exit, GameCode game)
    {
        var codes = Preceding(exit, 2);
        return codes is not null && codes[0].OpCode.Code == Code.Ldarg_0 && codes[1].OpCode.Code == Code.Call &&
            codes[1].Operand is MethodReference { Name: StartName } method && method.DeclaringType.FullName == game.Shop.FullName ? codes : null;
    }

    /// <summary>Patch Studio 1.0.0 and the original script wrote the whole schedule into Awake().</summary>
    private static Instruction[]? LegacyScheduleBefore(Instruction exit, GameCode game)
    {
        var codes = Preceding(exit, 10);
        if (codes is null) return null;
        Code[] layout = [Code.Ldarg_0, Code.Ldstr, Code.Ldarg_0, Code.Ldfld, Code.Brfalse_S, Code.Ldc_R4, Code.Br_S, Code.Ldc_R4, Code.Ldc_R4, Code.Call];
        for (var i = 0; i < layout.Length; i++)
        {
            var code = codes[i].OpCode.Code;
            if (code == Code.Brfalse) code = Code.Brfalse_S;
            if (code == Code.Br) code = Code.Br_S;
            if (code != layout[i]) return null;
        }
        return codes[1].Operand is TickName
            && codes[3].Operand is FieldReference flag && flag.FullName == game.IsEmoteShop.FullName
            && codes[4].Operand == codes[7] && codes[6].Operand == codes[8]
            && codes[9].Operand is MethodReference call && call.FullName == game.InvokeRepeating.FullName ? codes : null;
    }

    private static Instruction[]? Preceding(Instruction instruction, int count)
    {
        var result = new Instruction[count];
        for (var i = count - 1; i >= 0; i--)
        {
            instruction = instruction.Previous;
            if (instruction is null) return null;
            result[i] = instruction;
        }
        return result;
    }

    /// <summary>The members of the game that the patch depends on. Construction fails if any of them changed shape.</summary>
    private sealed class GameCode
    {
        public ModuleDefinition Module { get; }
        public TypeDefinition Shop { get; }
        public MethodDefinition Awake { get; }
        public FieldDefinition IsEmoteShop { get; }
        public FieldDefinition ChestIsReady { get; }
        public FieldDefinition OpeningChest { get; }
        public FieldDefinition Item { get; }
        public FieldDefinition Price { get; }
        public FieldDefinition PetsInstance { get; }
        public MethodDefinition CanBuy { get; }
        public MethodDefinition Buy { get; }
        public MethodDefinition CanSpendPets { get; }
        public MethodReference InvokeRepeating { get; }

        public GameCode(ModuleDefinition module)
        {
            Module = module;
            Shop = Type("BongoCat.Shop");
            var item = Type("BongoCat.ShopItem");
            var pets = Type("BongoCat.Pets");
            Awake = Method(Shop, "Awake", "System.Void");
            IsEmoteShop = Field(Shop, "_isEmoteShop", "System.Boolean");
            ChestIsReady = Field(Shop, "ChestIsReady", "System.Boolean");
            OpeningChest = Field(Shop, "_openingChest", "System.Boolean");
            Item = Field(Shop, "_shopItem", item.FullName);
            Price = Field(item, "Price", "System.Int32");
            PetsInstance = Field(pets, "Instance", pets.FullName, isStatic: true);
            CanBuy = Method(item, "CanBuy", "System.Boolean");
            Buy = Method(item, "Buy", "System.Void");
            CanSpendPets = Method(pets, "CanSpendPets", "System.Boolean", "System.Int32");
            if (Shop.BaseType?.FullName != "UnityEngine.MonoBehaviour") throw Unsupported("BongoCat.Shop is no longer a MonoBehaviour");
            if (Exits().Count == 0) throw Unsupported("BongoCat.Shop.Awake() never returns");

            var types = module.TypeSystem;
            var invoke = new MethodReference("InvokeRepeating", types.Void, Shop.BaseType) { HasThis = true };
            foreach (var type in new[] { types.String, types.Single, types.Single }) invoke.Parameters.Add(new(type));
            InvokeRepeating = invoke;
        }

        public List<Instruction> Exits() => Awake.Body.Instructions.Where(i => i.OpCode.Code == Code.Ret).ToList();

        public MethodDefinition? Injected(string name)
        {
            var matches = Shop.Methods.Where(m => m.Name == name).ToArray();
            if (matches.Length > 1) throw Unsupported($"BongoCat.Shop has several {name} methods");
            return matches.FirstOrDefault();
        }

        private TypeDefinition Type(string name) => Module.GetType(name) ?? throw Unsupported($"{name} was not found");

        private static FieldDefinition Field(TypeDefinition owner, string name, string type, bool isStatic = false) =>
            owner.Fields.SingleOrDefault(f => f.Name == name && f.IsStatic == isStatic && f.FieldType.FullName == type)
            ?? throw Unsupported($"{owner.FullName}.{name} was not found");

        private static MethodDefinition Method(TypeDefinition owner, string name, string returns, params string[] parameters) =>
            owner.Methods.SingleOrDefault(m => m.Name == name && !m.IsStatic && m.HasBody && m.ReturnType.FullName == returns
                && m.Parameters.Select(p => p.ParameterType.FullName).SequenceEqual(parameters))
            ?? throw Unsupported($"{owner.FullName}.{name}() was not found");

        private static InvalidDataException Unsupported(string reason) =>
            new($"This game build is not supported by this version of Patch Studio: {reason}.");
    }

    /// <summary>
    /// Writing the module makes Cecil load assemblies that define enum constants used by the game,
    /// such as Steamworks. They sit beside the game DLL.
    /// </summary>
    private sealed class FolderResolver(IEnumerable<string> folders) : IAssemblyResolver
    {
        private readonly Dictionary<string, AssemblyDefinition> loaded = new(StringComparer.OrdinalIgnoreCase);
        private readonly string[] folders = folders.ToArray();

        public AssemblyDefinition Resolve(AssemblyNameReference name) => Resolve(name, new ReaderParameters());

        public AssemblyDefinition Resolve(AssemblyNameReference name, ReaderParameters parameters)
        {
            if (loaded.TryGetValue(name.Name, out var assembly)) return assembly;
            // The name comes from the DLL being patched. A rooted or network path in it would replace the search folder.
            if (name.Name.Length == 0 || name.Name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                throw new InvalidDataException("This DLL contains an invalid assembly reference.");
            var path = folders.Select(folder => Path.Combine(folder, name.Name + ".dll")).FirstOrDefault(File.Exists)
                ?? throw new InvalidDataException($"{name.Name}.dll is needed to patch this build. Select your game folder, or keep the DLL beside the other files from the game's Managed folder.");
            parameters.AssemblyResolver = this;
            parameters.InMemory = true;
            return loaded[name.Name] = AssemblyDefinition.ReadAssembly(path, parameters);
        }

        public void Dispose()
        {
            foreach (var assembly in loaded.Values) assembly.Dispose();
            loaded.Clear();
        }
    }
}
