// SPDX-License-Identifier: GPL-3.0-or-later
using System.Globalization;
using System.Text.Json;
using CheatL.Core;
namespace CheatL.GodotProbe;

public sealed record Godot4TrialTarget(string Identity,string Fingerprint,Godot4Storage Storage,double Minimum,double Maximum,bool IntegerOnly=false)
{
    internal LinkedPointApply.Companion? Points { get; init; }
    internal Godot4Storage? LinkedEffectiveValue { get; init; }
    internal LinkedScalar? LinkedField { get; init; }
}
public static class Godot4Trial
{
    internal static string StorageBinding(Godot4TrialTarget target)
    {
        var storage = target.Storage;
        return EngineObservationBinding.Create(JsonSerializer.SerializeToUtf8Bytes(new
        {
            Purpose = "trial-storage",
            target.Identity, target.Fingerprint, target.Minimum, target.Maximum, target.IntegerOnly,
            storage.Address, Width = storage.Bytes.Length, storage.PairedValue, storage.BoolBitMask, storage.V8SmiTagged,
            storage.Field.Name, storage.Field.Type, storage.GuardAddress, Guard = storage.GuardBytes ?? [],
            Context = storage.ContextGuards ?? []
        }));
    }

    internal static bool SameContext(Godot4Storage expected, Godot4Storage current)
    {
        // A receipt for an earlier screen unit or an empty/wrapped guard cannot prove identity.
        static bool Valid(ulong address, byte[]? bytes) =>
            address != 0 && bytes is { Length: > 0 } && (ulong)(bytes.Length - 1) <= ulong.MaxValue - address;
        if (expected.Field.EditScale != current.Field.EditScale || expected.Field.EditUnit != current.Field.EditUnit ||
            expected.BoolBitMask != current.BoolBitMask || expected.V8SmiTagged != current.V8SmiTagged ||
            !double.IsFinite(expected.Field.EditScale) || expected.Field.EditScale <= 0 ||
            expected.GuardBytes != null && !Valid(expected.GuardAddress, expected.GuardBytes) ||
            current.GuardBytes != null && !Valid(current.GuardAddress, current.GuardBytes)) return false;
        var expectedGuards = expected.ContextGuards ?? [];
        var actualGuards = current.ContextGuards ?? [];
        return expectedGuards.Count == actualGuards.Count && expectedGuards.Zip(actualGuards)
            .All(pair => pair.First.Address == pair.Second.Address && Valid(pair.First.Address, pair.First.Bytes)
                && pair.Second.Bytes != null && pair.First.Bytes.SequenceEqual(pair.Second.Bytes));
    }
    public static byte[]? EncodeTarget(Godot4TrialTarget target,string value)
    {
        if (target.Storage.Field.Type == "Bool")
        {
            string trimmedBool = value.Trim().ToLowerInvariant();
            if (target.Storage.BoolBitMask != 0 && target.Storage.Bytes.Length == 1)
            {
                byte mask = target.Storage.BoolBitMask;
                byte cur = target.Storage.Bytes[0];
                return trimmedBool switch
                {
                    "true" or "1" => [(byte)(cur | mask)],
                    "false" or "0" => [(byte)(cur & ~mask)],
                    _ => null
                };
            }
            if (target.Storage.CustomBoolTrueBytes is { Length: > 0 } tb && target.Storage.CustomBoolFalseBytes is { Length: > 0 } fb
                && tb.Length == target.Storage.Bytes.Length && fb.Length == target.Storage.Bytes.Length)
            {
                return trimmedBool switch
                {
                    "true" or "1" => tb.ToArray(),
                    "false" or "0" => fb.ToArray(),
                    _ => null
                };
            }
            if (target.Storage.Bytes.Length == 8 && !target.Storage.PairedValue)
            {
                return trimmedBool switch
                {
                    "true" or "1" => BitConverter.GetBytes(1d),
                    "false" or "0" => BitConverter.GetBytes(0d),
                    _ => null
                };
            }
        }
        if (target.Storage.V8SmiTagged && target.Storage.Bytes.Length == 4)
        {
            if (!double.TryParse(value.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double smiDouble)
                || !double.IsFinite(smiDouble) || Math.Truncate(smiDouble) != smiDouble
                || smiDouble < -(1 << 30) || smiDouble > ((1 << 30) - 1)
                || smiDouble < target.Minimum || smiDouble > target.Maximum)
                return null;
            int tagged = unchecked((int)smiDouble << 1);
            return BitConverter.GetBytes(tagged);
        }
        var bytes=Encode(value,target.Storage.Field.Type,target.Minimum,target.Maximum,target.IntegerOnly);
        if(bytes==null)return null;
        if(!target.Storage.PairedValue)return bytes.Length==target.Storage.Bytes.Length?bytes:null;
        return bytes.Length==4 && target.Storage.Bytes.Length==8 ? bytes.Concat(bytes).ToArray():null;
    }
    public static byte[]? Encode(string text,string type,double minimum,double maximum,bool integerOnly)
    {
        string trimmed = text.Trim();
        if (type == "Bool") return trimmed.ToLowerInvariant() switch
        {
            "true" or "1" => [1],
            "false" or "0" => [0],
            _ => null
        };
        if (type == "Int64" && long.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out long exactI64))
        {
            if (exactI64 < minimum || exactI64 > maximum) return null;
            return BitConverter.GetBytes(exactI64);
        }
        if (type == "UInt64" && ulong.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out ulong exactU64))
        {
            if (exactU64 < minimum || exactU64 > maximum) return null;
            return BitConverter.GetBytes(exactU64);
        }
        if(!double.TryParse(trimmed,NumberStyles.Float,CultureInfo.InvariantCulture,out double n) || !double.IsFinite(n)
            || n<minimum || n>maximum || (integerOnly && Math.Truncate(n)!=n))return null;
        if(type=="Byte" && n>=byte.MinValue && n<=byte.MaxValue && Math.Truncate(n)==n)return [(byte)n];
        if(type=="SByte" && n>=sbyte.MinValue && n<=sbyte.MaxValue && Math.Truncate(n)==n)return [unchecked((byte)(sbyte)n)];
        if(type=="Int16" && n>=short.MinValue && n<=short.MaxValue && Math.Truncate(n)==n)return BitConverter.GetBytes((short)n);
        if(type=="UInt16" && n>=ushort.MinValue && n<=ushort.MaxValue && Math.Truncate(n)==n)return BitConverter.GetBytes((ushort)n);
        if(type=="Int32" && n>=int.MinValue && n<=int.MaxValue && Math.Truncate(n)==n)return BitConverter.GetBytes((int)n);
        if(type=="UInt32" && n>=uint.MinValue && n<=uint.MaxValue && Math.Truncate(n)==n)return BitConverter.GetBytes((uint)n);
        if(type=="Int64" && n>=-9_007_199_254_740_991d && n<=9_007_199_254_740_991d && Math.Truncate(n)==n)return BitConverter.GetBytes((long)n);
        if(type=="UInt64" && n>=0d && n<=9_007_199_254_740_991d && Math.Truncate(n)==n)return BitConverter.GetBytes((ulong)n);
        if(type=="Float32") {float f=(float)n;return float.IsFinite(f) && f>=minimum && f<=maximum?BitConverter.GetBytes(f):null;}
        return type=="Float64"?BitConverter.GetBytes(n):null;
    }

    internal static bool TryFormatStorageBytes(Godot4Storage storage, ReadOnlySpan<byte> bytes, out string formatted)
    {
        if (storage.Field.Type == "Bool")
        {
            if (storage.BoolBitMask != 0 && bytes.Length == 1)
            {
                formatted = (bytes[0] & storage.BoolBitMask) != 0 ? "true" : "false";
                return true;
            }
            if (storage.CustomBoolTrueBytes is { Length: > 0 } tb && storage.CustomBoolFalseBytes is { Length: > 0 } fb
                && bytes.Length == tb.Length)
            {
                if (bytes.SequenceEqual(tb)) { formatted = "true"; return true; }
                if (bytes.SequenceEqual(fb)) { formatted = "false"; return true; }
                formatted = "";
                return false;
            }
        }
        if (storage.V8SmiTagged)
        {
            if (bytes.Length != 4)
            {
                formatted = "";
                return false;
            }
            if ((bytes[0] & 1) != 0)
            {
                if (bytes.SequenceEqual(storage.Bytes) && !string.IsNullOrWhiteSpace(storage.Field.Value))
                {
                    formatted = storage.Field.Value;
                    return true;
                }
                formatted = "";
                return false;
            }
            formatted = (BitConverter.ToInt32(bytes) >> 1).ToString(CultureInfo.InvariantCulture);
            return true;
        }
        return TryFormatScalarBytes(storage.Field.Type, bytes, out formatted);
    }

    internal static bool TryFormatScalarBytes(string type, ReadOnlySpan<byte> bytes, out string formatted)
    {
        formatted = "";
        switch (type)
        {
            case "Bool":
                if (bytes.Length == 8)
                {
                    double d = BitConverter.ToDouble(bytes);
                    if (!double.IsFinite(d)) return false;
                    formatted = d != 0d ? "true" : "false";
                    return true;
                }
                if (bytes.Length == 1 && bytes[0] is 0 or 1)
                {
                    formatted = bytes[0] == 1 ? "true" : "false";
                    return true;
                }
                return false;
            case "Byte":
                if (bytes.Length != 1) return false;
                formatted = bytes[0].ToString(CultureInfo.InvariantCulture);
                return true;
            case "SByte":
                if (bytes.Length != 1) return false;
                formatted = unchecked((sbyte)bytes[0]).ToString(CultureInfo.InvariantCulture);
                return true;
            case "Int16":
                if (bytes.Length != 2) return false;
                formatted = BitConverter.ToInt16(bytes).ToString(CultureInfo.InvariantCulture);
                return true;
            case "UInt16":
                if (bytes.Length != 2) return false;
                formatted = BitConverter.ToUInt16(bytes).ToString(CultureInfo.InvariantCulture);
                return true;
            case "Int32":
                if (bytes.Length != 4) return false;
                formatted = BitConverter.ToInt32(bytes).ToString(CultureInfo.InvariantCulture);
                return true;
            case "UInt32":
                if (bytes.Length != 4) return false;
                formatted = BitConverter.ToUInt32(bytes).ToString(CultureInfo.InvariantCulture);
                return true;
            case "Int64":
                if (bytes.Length != 8) return false;
                formatted = BitConverter.ToInt64(bytes).ToString(CultureInfo.InvariantCulture);
                return true;
            case "UInt64":
                if (bytes.Length != 8) return false;
                formatted = BitConverter.ToUInt64(bytes).ToString(CultureInfo.InvariantCulture);
                return true;
            case "Float32":
                if (bytes.Length != 4) return false;
                float f = BitConverter.ToSingle(bytes);
                if (!float.IsFinite(f)) return false;
                formatted = f.ToString("R", CultureInfo.InvariantCulture);
                return true;
            case "Float64":
                if (bytes.Length != 8) return false;
                double v = BitConverter.ToDouble(bytes);
                if (!double.IsFinite(v)) return false;
                formatted = v.ToString("R", CultureInfo.InvariantCulture);
                return true;
            default:
                return false;
        }
    }
    public static EngineWriteResult Apply(IMemorySource source,long ticks,Godot4TrialTarget prior,EngineWriteRequest request,Func<Godot4TrialTarget?> resolve)
        =>ApplyCore(source,ticks,prior,request,resolve,true);
    internal static EngineWriteResult ApplyGameSwitch(IMemorySource source, long ticks, Godot4TrialTarget prior,
        EngineWriteRequest request, Func<Godot4TrialTarget?> resolve, Func<bool> postWriteGap)
        => ApplyCore(source, ticks, prior, request, resolve, true, immediateReadback: true, waitForPostWriteOwner: postWriteGap);
    internal static EngineWriteResult PrepareLiveLock(IMemorySource source, long ticks, Godot4TrialTarget prior,
        EngineWriteRequest request, Func<Godot4TrialTarget?> resolve, out Godot4TrialTarget? checkedBefore)
    {
        checkedBefore = null;
        if (!prior.Storage.Field.LiveLockTarget || !request.PreparingLock || !request.UserInitiated)
            return new(false, false, "当前字段没有获得固定目标锁定的显式授权。");
        Godot4TrialTarget? sampled = null;
        var result = ApplyCore(source, ticks, prior, request, resolve, true, target => sampled = target,
            immediateReadback: true, liveLockTarget: true);
        checkedBefore = sampled;
        return result;
    }
    internal static bool IsLiveTickDrift(string expectedText, string currentText, bool timerField = false)
    {
        if (string.Equals(expectedText, currentText, StringComparison.Ordinal)) return true;
        if (!double.TryParse(expectedText, NumberStyles.Float, CultureInfo.InvariantCulture, out double expected)
            || !double.TryParse(currentText, NumberStyles.Float, CultureInfo.InvariantCulture, out double current)
            || !double.IsFinite(expected) || !double.IsFinite(current))
            return false;
        double delta = Math.Abs(current - expected);
        return timerField
            ? delta <= Math.Max(3.0, Math.Abs(expected) * 0.15)
            : delta <= Math.Max(1.0, Math.Abs(expected) * 0.03);
    }
    internal static EngineWriteResult ApplyLiveFloat(IMemorySource source, long ticks, Godot4TrialTarget prior,
        EngineWriteRequest request, Func<Godot4TrialTarget?> resolve, out Godot4TrialTarget? checkedBefore)
    {
        checkedBefore = null;
        if (!prior.Storage.Field.LiveLockTarget || !request.UserInitiated)
            return new(false, false, "当前字段没有获得实时数值应用的显式授权。");
        Godot4TrialTarget? sampled = null;
        var result = ApplyCore(source, ticks, prior, request, resolve, true, target => sampled = target,
            immediateReadback: true, liveLockTarget: true);
        checkedBefore = sampled;
        return result;
    }
    // Used only to finish an already verified ordinary application on its
    // run record or its replacement object. The computed value requires an exact sample.
    internal static EngineWriteResult ApplyContinuation(IMemorySource source,long ticks,Godot4TrialTarget prior,
        EngineWriteRequest request,Func<Godot4TrialTarget?> resolve)
        => ApplyCore(source,ticks,prior,request,resolve,false,continuation:true);
    // Only an explicitly armed session may call this; ordinary trial requires a manual action.
    internal static EngineWriteResult ApplyArmedLock(IMemorySource source,long ticks,Godot4TrialTarget prior,
        EngineWriteRequest request,Func<Godot4TrialTarget?> resolve,out string observedBefore,
        Func<bool>? waitForPostWriteOwner = null)
    {
        if (prior.LinkedEffectiveValue != null)
        {
            observedBefore = prior.Storage.Field.Value;
            if (prior.Storage.Field.CanLock != true)
                return new(false, false, "当前倍率不支持锁定，没有写入。");
            return LinkedPointApply.ApplyEffective(source, ticks, prior, request with
            {
                ExpectedValue = observedBefore, StorageBinding = prior.Storage.Field.StorageBinding, PreparingLock = false
            }, resolve);
        }
        string before=request.ExpectedValue;
        var result=ApplyCore(source,ticks,prior,request,resolve,false,t=>before=t.Storage.Field.Value,
            waitForPostWriteOwner:waitForPostWriteOwner, liveLockTarget:prior.Storage.Field.LiveLockTarget);
        observedBefore=before;return result;
    }
    static EngineWriteResult ApplyCore(IMemorySource source,long ticks,Godot4TrialTarget prior,EngineWriteRequest request,Func<Godot4TrialTarget?> resolve,
        bool requirePause,Action<Godot4TrialTarget>? observePrewrite=null,bool continuation=false,
        Func<bool>? waitForPostWriteOwner=null,bool immediateReadback=false,bool liveLockTarget=false)
    {
        EngineWriteResult Reject(string why)=>new(false,false,why+"；没有写入。");
        bool requireOriginal = requirePause && !liveLockTarget || continuation;
        if(requirePause && !request.GamePaused && !request.UserInitiated)return Reject("没有显式手动操作授权");
        if(!source.IsAlive || source.StartTicks!=ticks || request.StartTicks!=ticks || request.Identity!=prior.Identity
            || request.Field!=prior.Storage.Field.Name || request.Type!=prior.Storage.Field.Type)return Reject("进程、归属或类型不匹配");
        if(request.DisplayScale is { } scale && (scale != prior.Storage.Field.EditScale || request.DisplayUnit != prior.Storage.Field.EditUnit))
            return Reject("数值的换算方式已变，请刷新后再试");
        if(requirePause && (prior.LinkedField!=null || request.StorageBinding!=null)
            && !string.Equals(request.StorageBinding,StorageBinding(prior),StringComparison.Ordinal))
            return Reject("字段存储已变化，请核对当前读数后重新应用");
        if(!liveLockTarget && request.ExpectedValue!=prior.Storage.Field.Value)return Reject("请求原值与已展示值不一致");
        var bytes=EncodeTarget(prior,request.NewValue);
        if(bytes==null)return Reject(request.Type == "Bool" ? "开关请输入 true、false、1 或 0"
            : $"目标须在{prior.Minimum}～{prior.Maximum}范围内；计数须为整数");
        bool SameMetadata(Godot4TrialTarget? t)=>t!=null && t.Identity==prior.Identity && t.Fingerprint==prior.Fingerprint
            && t.Storage.Address==prior.Storage.Address && t.Storage.Field.Type==request.Type && t.Storage.Field.Name==request.Field
            && t.Minimum==prior.Minimum && t.Maximum==prior.Maximum && t.IntegerOnly==prior.IntegerOnly && t.Storage.Bytes.Length==prior.Storage.Bytes.Length
            && t.Storage.PairedValue==prior.Storage.PairedValue
            && t.Storage.GuardAddress==prior.Storage.GuardAddress && (t.Storage.GuardBytes??[]).SequenceEqual(prior.Storage.GuardBytes??[])
            && SameContext(prior.Storage, t.Storage);
        var first=resolve();
        if(!SameMetadata(first) || requireOriginal && !first!.Storage.Bytes.SequenceEqual(prior.Storage.Bytes))return Reject("对象关系、成员存储、修正引用或原值已变化");
        var second=resolve();
        if(!SameMetadata(second) || requireOriginal && !second!.Storage.Bytes.SequenceEqual(prior.Storage.Bytes))return Reject("对象关系、成员存储、修正引用或原值已变化");
        // An explicitly armed fixed target permits natural value changes, but
        // every location/type/owner/guard must still survive both resolutions.
        // The final immediately-before-write comparison uses the newest sample.
        var expected=requireOriginal?prior:second!;
        var storage=prior.Storage;
        var final=new byte[storage.Bytes.Length];
        bool CurrentProcess()=>source.IsAlive && source.StartTicks==ticks;
        bool ReadOriginal()=>CurrentProcess() && source.Read(storage.Address,final,final.Length);
        if(!ReadOriginal())return Reject("写前原值读取失败");
        bool matchedBeforeGuards=final.SequenceEqual(expected.Storage.Bytes);
        foreach (var context in prior.Storage.ContextGuards ?? [])
        {
            var actual = new byte[context.Bytes.Length];
            if (!source.Read(context.Address, actual, actual.Length) || !actual.SequenceEqual(context.Bytes))
                return Reject("写前字段存储归属复核失败");
        }
        bool readTogether=false;
        if(storage.GuardBytes is {} guard)
        {
            // Sample adjacent key/type bytes and payload together, regardless of their order.
            bool guardBefore = storage.GuardAddress <= storage.Address
                && storage.Address - storage.GuardAddress == (ulong)guard.Length;
            bool guardAfter = guard.Length > 0 && storage.GuardAddress > storage.Address
                && storage.GuardAddress - storage.Address == (ulong)final.Length;
            readTogether = guardBefore || guardAfter;
            ulong readAddress = guardAfter ? storage.Address : storage.GuardAddress;
            int guardOffset = guardAfter ? final.Length : 0;
            var guardedValue = new byte[guard.Length + (readTogether ? final.Length : 0)];
            if (!CurrentProcess() || !source.Read(readAddress, guardedValue, guardedValue.Length)
                || !guardedValue.AsSpan(guardOffset, guard.Length).SequenceEqual(guard))return Reject("写前Variant类型复核失败");
            if (readTogether) guardedValue.AsSpan(guardBefore ? guard.Length : 0, final.Length).CopyTo(final);
        }
        if(!readTogether && !ReadOriginal())return Reject("写前原值读取失败");
        if (liveLockTarget)
        {
            // The target is an absolute value. The latest typed read supplies the before-value after the owner guards.
            int liveScalarSize = prior.Storage.PairedValue ? 4 : final.Length;
            string? observed = TryFormatStorageBytes(prior.Storage, final.AsSpan(0, liveScalarSize), out string liveFormatted)
                ? liveFormatted : null;
            if (observed == null || (EncodeTarget(prior with { Storage = prior.Storage with { Bytes = final } }, observed) == null
                && !(double.TryParse(observed, NumberStyles.Float, CultureInfo.InvariantCulture, out double finiteObserved)
                    && double.IsFinite(finiteObserved)
                    && (!requirePause || request.Field == "engine.TimeScale"))))
                return Reject("实时原值超出字段有效范围");
            expected = expected with { Storage = expected.Storage with
            {
                Bytes = final, Field = expected.Storage.Field with { Value = observed }
            } };
            if (prior.Storage.BoolBitMask != 0)
                bytes = EncodeTarget(expected, request.NewValue) ?? bytes;
        }
        else if(!matchedBeforeGuards || !final.SequenceEqual(expected.Storage.Bytes))return requirePause?Reject("写前原值复核失败")
            :new(false,false,"本次数值在最终复核时发生变化，未写入；保留已启用目标，下一脉冲重新核对。",TransientConflict:true);
        observePrewrite?.Invoke(expected);
        // Explicitly requested verification may arm a lock on a value already at its goal.
        // All ownership/original/tag checks above still run; this is not a write attempt.
        if(bytes.SequenceEqual(expected.Storage.Bytes))return new(false,true,"目标与当前存储一致，完整核对通过；无需写入。",ObservedValue:expected.Storage.Field.Value);
        try
        {
            if(!source.Write(prior.Storage.Address,bytes))return new(true,false,"已尝试写入但未确认完整写入；不会重试或回滚。");
            if(!requirePause || immediateReadback)
            {
                string operation = continuation ? "生命应用" : liveLockTarget && requirePause ? (request.PreparingLock ? "锁定准备" : "应用") : requirePause ? "开关应用" : "锁定";
                // Establish the immediate storage outcome before the slower full
                // ownership resolver. A later normal HP/stat change is a later
                // sample, not evidence that this immediate readback failed.
                var immediate=new byte[bytes.Length];
                if(!source.Read(prior.Storage.Address,immediate,immediate.Length))
                    return new(true,false,$"{operation}写后即时读取失败，结果未确认；不会重试或回滚。");
                int scalarSize=prior.Storage.PairedValue?4:immediate.Length;
                string? observed = TryFormatStorageBytes(prior.Storage, immediate.AsSpan(0, scalarSize), out string immediateFormatted)
                    ? immediateFormatted : null;
                if(!immediate.SequenceEqual(bytes))
                {
                    bool liveGameMutation = prior.Storage.Field.Type != "Bool" && !immediate.SequenceEqual(expected.Storage.Bytes);
                    if (requirePause && liveLockTarget && request.PreparingLock
                        && (liveGameMutation
                            || prior.Storage.Field.RevertProne || prior.Storage.Field.ObservedSnapback
                            || TrainerCatalog.RequiresLockOnlyControl(prior.Storage.Field)
                            || TrainerCatalog.IsRevertProneCurrentHealth(prior.Storage.Field)))
                    {
                        Godot4TrialTarget? lockVerify;
                        try { lockVerify = resolve(); }
                        catch (Godot4ValueRaceException) { lockVerify = null; }
                        bool stillOwnedRevert = SameMetadata(lockVerify) && source.IsAlive && source.StartTicks == ticks;
                        if (stillOwnedRevert && prior.Storage.ContextGuards is { Count: > 0 } revertCtx)
                        {
                            foreach (var ctx in revertCtx)
                            {
                                var actualCtx = new byte[ctx.Bytes.Length];
                                if (!source.Read(ctx.Address, actualCtx, actualCtx.Length) || !actualCtx.SequenceEqual(ctx.Bytes))
                                { stillOwnedRevert = false; break; }
                            }
                        }
                        if (stillOwnedRevert && prior.Storage.GuardBytes is { } lockGuard)
                        {
                            var freshLockGuard = new byte[lockGuard.Length];
                            stillOwnedRevert = source.Read(prior.Storage.GuardAddress, freshLockGuard, freshLockGuard.Length)
                                && freshLockGuard.SequenceEqual(lockGuard);
                        }
                        if (stillOwnedRevert)
                            return new(true, true, $"{operation}已写入并完成归属复核（数值随即被游戏重写，交由锁定持续接管）。",
                                ObservedValue: request.NewValue);
                    }
                    return new(true,false,$"{operation}写后即时原始回读与目标不一致，结果未确认；不会重试或回滚。",ObservedValue:observed);
                }
                Godot4TrialTarget? verifiedAfter;
                try {verifiedAfter=resolve();}
                catch(Godot4ValueRaceException)
                {
                    // The immediate raw readback above has already succeeded.
                    // Retry only the read-only graph proof once; never repeat
                    // the write or accept a stale owner/address after a race.
                    try {verifiedAfter=resolve();}
                    catch(Godot4ValueRaceException)
                    {
                        return new(true,false,$"{operation}写后即时原始回读一致，但两次归属复核均遇数值竞争；停止本项操作。",ObservedValue:observed);
                    }
                }
                if(verifiedAfter==null && CurrentProcess() && waitForPostWriteOwner?.Invoke()==true)
                    return new(true,false,$"{operation}写后即时原始回读一致，等待重新核对原归属。",ObservedValue:observed);
                bool stillOwned=SameMetadata(verifiedAfter) && source.IsAlive && source.StartTicks==ticks;
                if(stillOwned && prior.Storage.GuardBytes is {} afterGuard)
                {
                    var freshGuard=new byte[afterGuard.Length];
                    stillOwned=source.Read(prior.Storage.GuardAddress,freshGuard,freshGuard.Length) && freshGuard.SequenceEqual(afterGuard);
                }
                return new(true,stillOwned,stillOwned
                    ?$"{operation}写后即时原始回读一致，归属与类型已再次核对，实际作用待验证。"
                    :"已写入且即时原始回读一致，但随后归属、类型、守卫或进程核验失败；结果未确认，不会重试或回滚。",ObservedValue:observed);
            }
            var after=resolve();
            bool identity=SameMetadata(after);
            bool matched=identity && after!.Storage.Bytes.SequenceEqual(bytes);
            return new(true,matched,matched?requirePause
                ?(prior.Storage.PairedValue?"基础与总计均已设为目标，即时回读一致；未保留旧加成，实际作用待验证。":"已应用，存储回读一致；请在游戏中核对实际效果。")
                :"实验锁定本次回写即时回读一致；这仅是存储证据，实际作用待验证。"
                :"已写入但回读/关系随后变化；结果未确认，不会重试或回滚。",ObservedValue:identity?after!.Storage.Field.Value:null);
        }
        catch(Exception ex){return new(true,false,"写入后结果未确认："+ex.Message+"；不会重试或回滚。");}
    }
}
