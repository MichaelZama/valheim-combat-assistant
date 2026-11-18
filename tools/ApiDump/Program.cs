// Read-only metadata/IL reader for local discovery. Never loads or executes the inspected assembly.
// Usage: ApiDump <assembly.dll> <Type>[.<Member>] ...  [--il]   (--il prints method bodies with resolved tokens)
//        ApiDump <assembly.dll> --callers <Type>.<Member>       (lists methods whose IL references the member)
using System.Collections.Immutable;
using System.Reflection;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text;

if (args.Length < 2) { Console.Error.WriteLine("ApiDump <dll> <Type[.Member]>... [--il] | --callers <Type.Member>"); return 2; }
using var stream = File.OpenRead(args[0]);
using var pe = new PEReader(stream);
var md = pe.GetMetadataReader();
var provider = new NameProvider(md);
bool il = args.Contains("--il");
var opcodes = typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static).Select(f => (OpCode)f.GetValue(null)!)
    .ToDictionary(o => (ushort)o.Value);

string TypeName(TypeDefinitionHandle h)
{
    var t = md.GetTypeDefinition(h);
    var name = md.GetString(t.Name);
    var ns = md.GetString(t.Namespace);
    if (t.GetDeclaringType() is { IsNil: false } d) return TypeName(d) + "/" + name;
    return string.IsNullOrEmpty(ns) ? name : ns + "." + name;
}
string MethodSig(MethodDefinitionHandle h)
{
    var m = md.GetMethodDefinition(h);
    var sig = m.DecodeSignature(provider, null);
    var names = m.GetParameters().Select(p => md.GetParameter(p)).Where(p => p.SequenceNumber > 0)
        .ToDictionary(p => p.SequenceNumber, p => md.GetString(p.Name));
    var ps = sig.ParameterTypes.Select((t, i) => t + " " + (names.TryGetValue(i + 1, out var n) ? n : "p" + i));
    var attrs = m.Attributes;
    var vis = (attrs & MethodAttributes.MemberAccessMask) switch
    { MethodAttributes.Public => "public", MethodAttributes.Private => "private", MethodAttributes.Family => "protected",
      MethodAttributes.Assembly => "internal", _ => "other" };
    var mod = (attrs & MethodAttributes.Static) != 0 ? " static" : (attrs & MethodAttributes.Virtual) != 0 ? " virtual" : "";
    return $"{vis}{mod} {sig.ReturnType} {md.GetString(m.Name)}({string.Join(", ", ps)}) [0x{MetadataTokens.GetToken(h):X8}]";
}
string Token(int token)
{
    var handle = MetadataTokens.EntityHandle(token);
    switch (handle.Kind)
    {
        case HandleKind.MethodDefinition:
            { var m = md.GetMethodDefinition((MethodDefinitionHandle)handle); return TypeName(m.GetDeclaringType()) + "::" + md.GetString(m.Name); }
        case HandleKind.MemberReference:
            {
                var r = md.GetMemberReference((MemberReferenceHandle)handle);
                return provider.Parent(r.Parent) + "::" + md.GetString(r.Name);
            }
        case HandleKind.FieldDefinition:
            { var f = md.GetFieldDefinition((FieldDefinitionHandle)handle); return TypeName(f.GetDeclaringType()) + "::" + md.GetString(f.Name); }
        case HandleKind.TypeDefinition: return TypeName((TypeDefinitionHandle)handle);
        case HandleKind.TypeReference: return provider.GetTypeFromReference(md, (TypeReferenceHandle)handle, 0);
        case HandleKind.MethodSpecification:
            { var s = md.GetMethodSpecification((MethodSpecificationHandle)handle); return Token(MetadataTokens.GetToken(s.Method)) + "<>"; }
        case HandleKind.TypeSpecification: return "typespec";
        default: return handle.Kind.ToString();
    }
}
IEnumerable<(int Offset, OpCode Op, string Operand)> Disassemble(MethodBodyBlock body)
{
    var r = body.GetILReader();
    while (r.RemainingBytes > 0)
    {
        int offset = r.Offset;
        ushort code = r.ReadByte();
        if (code == 0xFE) code = (ushort)(0xFE00 | r.ReadByte());
        var op = opcodes[code];
        string operand = op.OperandType switch
        {
            OperandType.InlineNone => "",
            OperandType.ShortInlineBrTarget => "IL_" + (r.ReadSByte() + r.Offset).ToString("X4"),
            OperandType.InlineBrTarget => "IL_" + (r.ReadInt32() + r.Offset).ToString("X4"),
            OperandType.ShortInlineI => r.ReadSByte().ToString(),
            OperandType.ShortInlineVar => r.ReadByte().ToString(),
            OperandType.InlineVar => r.ReadUInt16().ToString(),
            OperandType.InlineI => r.ReadInt32().ToString(),
            OperandType.InlineI8 => r.ReadInt64().ToString(),
            OperandType.ShortInlineR => r.ReadSingle().ToString("R"),
            OperandType.InlineR => r.ReadDouble().ToString("R"),
            OperandType.InlineString => "\"" + md.GetUserString(MetadataTokens.UserStringHandle(r.ReadInt32())) + "\"",
            OperandType.InlineSwitch => string.Join(",", Enumerable.Range(0, r.ReadInt32()).Select(_ => r.ReadInt32())),
            _ => Token(r.ReadInt32())
        };
        yield return (offset, op, operand);
    }
}
IEnumerable<MethodDefinitionHandle> AllMethods() => md.TypeDefinitions.SelectMany(t => md.GetTypeDefinition(t).GetMethods());

if (args[1] == "--verify")
{
    // Exact signatures the plugin binds (GameBindings.cs + direct calls). Each must exist exactly once.
    string[] expected =
    [
        "Player::public Void SetControls(UnityEngine.Vector3 movedir, Boolean attack, Boolean attackHold, Boolean secondaryAttack, Boolean secondaryAttackHold, Boolean block, Boolean blockHold, Boolean jump, Boolean crouch, Boolean run, Boolean autoRun, Boolean dodge)",
        "Player::private Void Dodge(UnityEngine.Vector3 dodgeDir)",
        "Player::private Void UpdateDodge(Single dt)",
        "Player::public Void UseHotbarItem(Int32 index)",
        "Player::public virtual Boolean ConsumeItem(Inventory inventory, ItemDrop/ItemData item, Boolean checkWorldLevel)",
        "Player::public virtual Boolean CanConsumeItem(ItemDrop/ItemData item, Boolean checkWorldLevel)",
        "Player::protected virtual Boolean TakeInput()",
        "Player::private Single GetDodgeStaminaUse()",
        "Player::public virtual Boolean InDodge()",
        "Player::public virtual Boolean IsDodgeInvincible()",
        "Player::public Single GetStamina()",
        "Player::public virtual Single GetMaxStamina()",
        "Player::public virtual Boolean HaveStamina(Single amount)",
        "Player::public IDoodadController GetDoodadController()",
        "Player::public virtual Boolean InPlaceMode()",
        "Humanoid::public Void UseItem(Inventory inventory, ItemDrop/ItemData item, Boolean fromInventoryGui)",
        "Humanoid::public virtual Boolean CanConsumeItem(ItemDrop/ItemData item, Boolean checkWorldLevel)",
        "Humanoid::public Inventory GetInventory()",
        "Humanoid::public virtual UnityEngine.GameObject GetHoverObject()",
        "Attack::public Boolean Start(Humanoid character, UnityEngine.Rigidbody body, ZSyncAnimation zanim, CharacterAnimEvent animEvent, VisEquipment visEquipment, ItemDrop/ItemData weapon, Attack previousAttack, Single timeSinceLastAttack, Single attackDrawPercentage)",
        "Attack::public Void OnAttackTrigger()",
        "ZSyncAnimation::private Void RPC_SetTrigger(Int64 sender, String name)",
        "Projectile::public virtual Void Setup(Character owner, UnityEngine.Vector3 velocity, Single hitNoise, HitData hitData, ItemDrop/ItemData item, ItemDrop/ItemData ammo)",
        "Character::private Void RPC_Damage(Int64 sender, HitData hit)",
        "Character::public Single GetHealth()",
        "Character::public Single GetMaxHealth()",
        "Character::public SEMan GetSEMan()",
        "Character::public UnityEngine.Vector3 GetLookDir()",
        "SEMan::public System.Collections.Generic.List`1<StatusEffect> GetStatusEffects()",
        "SEMan::public Boolean HaveStatusEffect(Int32 nameHash)",
        "SEMan::public Boolean HaveStatusEffectCategory(String cat)",
        "StatusEffect::public Int32 NameHash()",
        "StatusEffect::public Single GetRemaningTime()",
        "StatusEffect::public Single GetDuration()",
        "Inventory::public ItemDrop/ItemData GetItemAt(Int32 x, Int32 y)",
        "ObjectDB::public UnityEngine.GameObject GetItemPrefab(ItemDrop/ItemData/SharedData sharedData)",
        "HitData::public Character GetAttacker()",
    ];
    int failures = 0;
    foreach (var e in expected)
    {
        var sep = e.IndexOf("::", StringComparison.Ordinal);
        var type = e[..sep];
        var sig = e[(sep + 2)..];
        var th = md.TypeDefinitions.FirstOrDefault(t => TypeName(t) == type);
        int count = th.IsNil ? 0 : md.GetTypeDefinition(th).GetMethods().Count(m => MethodSig(m).StartsWith(sig + " [", StringComparison.Ordinal));
        if (count != 1) failures++;
        Console.WriteLine((count == 1 ? "OK      " : count == 0 ? "MISSING " : "AMBIG   ") + e);
    }
    Console.WriteLine(failures == 0 ? "RESULT: all bindings resolved exactly once" : $"RESULT: {failures} binding(s) failed");
    return failures == 0 ? 0 : 1;
}
if (args[1] == "--callers")
{
    var target = args[2];
    foreach (var h in AllMethods())
    {
        var m = md.GetMethodDefinition(h);
        if (m.RelativeVirtualAddress == 0) continue;
        var body = pe.GetMethodBody(m.RelativeVirtualAddress);
        if (Disassemble(body).Any(i => i.Operand == target))
            Console.WriteLine(TypeName(m.GetDeclaringType()) + "::" + md.GetString(m.Name));
    }
    return 0;
}
foreach (var query in args.Skip(1).Where(a => !a.StartsWith("--")))
{
    var dot = query.IndexOf("::", StringComparison.Ordinal);
    var typeName = dot < 0 ? query : query[..dot];
    var member = dot < 0 ? null : query[(dot + 2)..];
    var th = md.TypeDefinitions.FirstOrDefault(t => TypeName(t) == typeName);
    if (th.IsNil) { Console.WriteLine($"## {typeName}: NOT FOUND"); continue; }
    var td = md.GetTypeDefinition(th);
    var baseName = td.BaseType.IsNil ? "" : provider.Parent(td.BaseType);
    Console.WriteLine($"## {typeName} : {baseName}");
    if (member is null)
        foreach (var fh in td.GetFields())
        {
            var f = md.GetFieldDefinition(fh);
            var st = (f.Attributes & FieldAttributes.Static) != 0 ? "static " : "";
            Console.WriteLine($"  field {st}{f.DecodeSignature(provider, null)} {md.GetString(f.Name)}");
        }
    foreach (var mh in td.GetMethods())
    {
        var m = md.GetMethodDefinition(mh);
        if (member is not null && md.GetString(m.Name) != member) continue;
        Console.WriteLine("  " + MethodSig(mh));
        if ((il || member is not null) && m.RelativeVirtualAddress != 0)
            foreach (var i in Disassemble(pe.GetMethodBody(m.RelativeVirtualAddress)))
                Console.WriteLine($"    IL_{i.Offset:X4} {i.Op.Name} {i.Operand}");
    }
}
return 0;

sealed class NameProvider(MetadataReader md) : ISignatureTypeProvider<string, object?>
{
    public string Parent(EntityHandle h) => h.Kind switch
    {
        HandleKind.TypeReference => GetTypeFromReference(md, (TypeReferenceHandle)h, 0),
        HandleKind.TypeDefinition => GetTypeFromDefinition(md, (TypeDefinitionHandle)h, 0),
        HandleKind.TypeSpecification => md.GetTypeSpecification((TypeSpecificationHandle)h).DecodeSignature(this, null),
        _ => h.Kind.ToString()
    };
    public string GetArrayType(string e, ArrayShape s) => e + "[,]";
    public string GetByReferenceType(string e) => "ref " + e;
    public string GetFunctionPointerType(MethodSignature<string> s) => "fnptr";
    public string GetGenericInstantiation(string g, ImmutableArray<string> a) => g + "<" + string.Join(",", a) + ">";
    public string GetGenericMethodParameter(object? c, int i) => "!!" + i;
    public string GetGenericTypeParameter(object? c, int i) => "!" + i;
    public string GetModifiedType(string m, string u, bool r) => u;
    public string GetPinnedType(string e) => e;
    public string GetPointerType(string e) => e + "*";
    public string GetPrimitiveType(PrimitiveTypeCode t) => t.ToString();
    public string GetSZArrayType(string e) => e + "[]";
    public string GetTypeFromDefinition(MetadataReader r, TypeDefinitionHandle h, byte k)
    {
        var t = r.GetTypeDefinition(h);
        var n = r.GetString(t.Name);
        if (t.GetDeclaringType() is { IsNil: false } d) return GetTypeFromDefinition(r, d, k) + "/" + n;
        var ns = r.GetString(t.Namespace);
        return string.IsNullOrEmpty(ns) ? n : ns + "." + n;
    }
    public string GetTypeFromReference(MetadataReader r, TypeReferenceHandle h, byte k)
    {
        var t = r.GetTypeReference(h);
        var ns = r.GetString(t.Namespace);
        var n = r.GetString(t.Name);
        if (t.ResolutionScope.Kind == HandleKind.TypeReference) return GetTypeFromReference(r, (TypeReferenceHandle)t.ResolutionScope, k) + "/" + n;
        return string.IsNullOrEmpty(ns) ? n : ns + "." + n;
    }
    public string GetTypeFromSpecification(MetadataReader r, object? c, TypeSpecificationHandle h, byte k) =>
        r.GetTypeSpecification(h).DecodeSignature(this, c);
}
