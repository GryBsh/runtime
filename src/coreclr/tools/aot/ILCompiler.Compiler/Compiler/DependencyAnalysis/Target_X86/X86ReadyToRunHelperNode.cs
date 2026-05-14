// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// X86 ReadyToRunHelperNode bodies. Ported from Target_X64/X64ReadyToRunHelperNode.cs
// (MIT, same dotnet/runtime tree) with adaptations for 32-bit pointers and
// no REX prefix on x86. Before this port the file emitted `int3` for every
// case except GetNonGCStaticBase, leaving x86 NativeAOT unable to emit
// working virtual calls, GC static base loads, delegate ctors, or virtual
// function resolutions.

using System;
using System.Diagnostics;

using ILCompiler.DependencyAnalysis.X86;

using Internal.TypeSystem;

namespace ILCompiler.DependencyAnalysis
{
    /// <summary>
    /// X86 specific portions of ReadyToRunHelperNode
    /// </summary>
    public partial class ReadyToRunHelperNode
    {
        protected override void EmitCode(NodeFactory factory, ref X86Emitter encoder, bool relocsOnly)
        {
            switch (Id)
            {
                case ReadyToRunHelperId.VirtualCall:
                    {
                        MethodDesc targetMethod = (MethodDesc)Target;

                        Debug.Assert(!targetMethod.OwningType.IsInterface);
                        Debug.Assert(!targetMethod.CanMethodBeInSealedVTable());

                        // mov result, [this]      ; result = receiver.MethodTable*
                        AddrMode loadFromThisPtr = new AddrMode(encoder.TargetRegister.Arg0, null, 0, 0, AddrModeSize.Int32);
                        encoder.EmitMOV(encoder.TargetRegister.Result, ref loadFromThisPtr);

                        int pointerSize = factory.Target.PointerSize;
                        int slot = 0;
                        if (!relocsOnly)
                        {
                            slot = VirtualMethodSlotHelper.GetVirtualMethodSlot(factory, targetMethod, targetMethod.OwningType);
                            Debug.Assert(slot != -1);
                        }

                        // jmp [result + vtableOffset + slot * pointerSize]
                        AddrMode jmpAddrMode = new AddrMode(encoder.TargetRegister.Result, null,
                            EETypeNode.GetVTableOffset(pointerSize) + (slot * pointerSize), 0, AddrModeSize.Int32);
                        encoder.EmitJmpToAddrMode(ref jmpAddrMode);
                    }
                    break;

                case ReadyToRunHelperId.GetNonGCStaticBase:
                    {
                        // Pre-existing implementation, unchanged.
                        MetadataType target = (MetadataType)Target;
                        bool hasLazyStaticConstructor = factory.PreinitializationManager.HasLazyStaticConstructor(target);
                        encoder.EmitMOV(encoder.TargetRegister.Result, factory.TypeNonGCStaticsSymbol(target));

                        if (!hasLazyStaticConstructor)
                        {
                            encoder.EmitRET();
                        }
                        else
                        {
                            // We need to trigger the cctor before returning the base. It is stored at the beginning of the non-GC statics region.
                            encoder.EmitMOV(encoder.TargetRegister.Arg0, factory.TypeNonGCStaticsSymbol(target), -NonGCStaticsNode.GetClassConstructorContextSize(factory.Target));

                            AddrMode initialized = new AddrMode(encoder.TargetRegister.Arg0, null, 0, 0, AddrModeSize.Int32);
                            encoder.EmitCMP(ref initialized, 0);
                            encoder.EmitRETIfEqual();

                            encoder.EmitMOV(encoder.TargetRegister.Arg1, encoder.TargetRegister.Result);
                            encoder.EmitJMP(factory.HelperEntrypoint(HelperEntrypoint.EnsureClassConstructorRunAndReturnNonGCStaticBase));
                        }
                    }
                    break;

                case ReadyToRunHelperId.GetThreadStaticBase:
                    {
                        // TLS access on x86 requires platform-specific encoding (fs/gs segment
                        // selectors with linker-resolved TLS offsets). DosCoreLib has no
                        // thread-static surface, so leave as int3 — a runtime trap if anything
                        // ever reaches it.
                        encoder.EmitINT3();
                    }
                    break;

                case ReadyToRunHelperId.GetGCStaticBase:
                    {
                        MetadataType target = (MetadataType)Target;

                        // lea result, [TypeGCStatics]
                        // mov result, [result]   ; deref the GCStatics handle to get the base
                        encoder.EmitLEA(encoder.TargetRegister.Result, factory.TypeGCStaticsSymbol(target));
                        AddrMode loadFromResult = new AddrMode(encoder.TargetRegister.Result, null, 0, 0, AddrModeSize.Int32);
                        encoder.EmitMOV(encoder.TargetRegister.Result, ref loadFromResult);

                        if (!factory.PreinitializationManager.HasLazyStaticConstructor(target))
                        {
                            encoder.EmitRET();
                        }
                        else
                        {
                            // Trigger the cctor before returning the base. The initialized flag
                            // lives right before the NonGCStatics region.
                            encoder.EmitLEA(encoder.TargetRegister.Arg0, factory.TypeNonGCStaticsSymbol(target),
                                -NonGCStaticsNode.GetClassConstructorContextSize(factory.Target));

                            AddrMode initialized = new AddrMode(encoder.TargetRegister.Arg0, null, 0, 0, AddrModeSize.Int32);
                            encoder.EmitCMP(ref initialized, 0);
                            encoder.EmitRETIfEqual();

                            encoder.EmitMOV(encoder.TargetRegister.Arg1, encoder.TargetRegister.Result);
                            encoder.EmitJMP(factory.HelperEntrypoint(HelperEntrypoint.EnsureClassConstructorRunAndReturnGCStaticBase));
                        }
                    }
                    break;

                case ReadyToRunHelperId.DelegateCtor:
                    {
                        // Caller (newobj lowering) invoked us as if we were the
                        // delegate's ctor, so we enter with the managed-fastcall
                        // convention for `Func<...>..ctor(target, fnptr)`:
                        //   ECX     = `this` (newly-allocated delegate)
                        //   EDX     = target / firstParameter
                        //   [esp+4] = caller's fnptr (the IL-supplied `&Method`,
                        //             which we discard — ILC has a properly
                        //             resolved target we use instead)
                        //
                        // Tail-call into the real Initialize* method:
                        //
                        //   push <resolved fnptr>            ; arg 2 (leftmost stack)
                        //   [push <thunk>]                   ; arg 3 if applicable
                        //   call <Initialize*>               ; managed fastcall:
                        //                                    ;   ret 4 (no thunk) or ret 8 (thunk)
                        //   ret 4                            ; clean caller's pushed fnptr
                        //
                        // Stack-frame math: caller pushed 1 fnptr arg before
                        // `call helper`; helper's `ret 4` and the Initialize*'s
                        // own `ret 4|8` net out to esp += 8|12, which lands at
                        // the caller's pre-push position regardless of variant.
                        //
                        // Push order matches NativeAOT's managed-fastcall on
                        // x86: leftmost stack arg first (so it ends up at the
                        // HIGHER address — `[ebp+12]` for arg2 with thunk —
                        // verified empirically in EH.asm's RhpThrowEx prologue).
                        DelegateCreationInfo dci = (DelegateCreationInfo)Target;
                        if (dci.TargetNeedsVTableLookup)
                            throw new NotImplementedException("x86 delegate ctor with vtable lookup");

                        // push imm32 (target fnptr).
                        encoder.Builder.EmitByte(0x68);
                        encoder.Builder.EmitReloc(dci.GetTargetNode(factory), RelocType.IMAGE_REL_BASED_HIGHLOW);

                        if (dci.Thunk != null)
                        {
                            Debug.Assert(dci.Constructor.Method.Signature.Length == 3);
                            encoder.Builder.EmitByte(0x68);
                            encoder.Builder.EmitReloc(dci.Thunk, RelocType.IMAGE_REL_BASED_HIGHLOW);
                        }
                        else
                        {
                            Debug.Assert(dci.Constructor.Method.Signature.Length == 2);
                        }

                        // call rel32 (Initialize*).
                        encoder.Builder.EmitByte(0xE8);
                        encoder.Builder.EmitReloc(dci.Constructor, RelocType.IMAGE_REL_BASED_REL32);

                        // ret 4 (pop caller's fnptr arg).
                        encoder.Builder.EmitByte(0xC2);
                        encoder.Builder.EmitShort(4);
                    }
                    break;

                case ReadyToRunHelperId.ResolveVirtualFunction:
                    {
                        MethodDesc targetMethod = (MethodDesc)Target;
                        if (targetMethod.OwningType.IsInterface)
                        {
                            // Interface dispatch — load cell address into Arg1, jump to resolver.
                            encoder.EmitLEA(encoder.TargetRegister.Arg1, factory.InterfaceDispatchCell(targetMethod));
                            encoder.EmitJMP(factory.ExternSymbol("RhpResolveInterfaceMethod"));
                        }
                        else
                        {
                            if (relocsOnly)
                                break;

                            // result = receiver.MethodTable*
                            AddrMode loadFromThisPtr = new AddrMode(encoder.TargetRegister.Arg0, null, 0, 0, AddrModeSize.Int32);
                            encoder.EmitMOV(encoder.TargetRegister.Result, ref loadFromThisPtr);

                            Debug.Assert(!targetMethod.CanMethodBeInSealedVTable());
                            int slot = VirtualMethodSlotHelper.GetVirtualMethodSlot(factory, targetMethod, targetMethod.OwningType);
                            Debug.Assert(slot != -1);

                            // result = [result + vtableOffset + slot*pointerSize]
                            AddrMode loadFromSlot = new AddrMode(encoder.TargetRegister.Result, null,
                                EETypeNode.GetVTableOffset(factory.Target.PointerSize) + (slot * factory.Target.PointerSize),
                                0, AddrModeSize.Int32);
                            encoder.EmitMOV(encoder.TargetRegister.Result, ref loadFromSlot);
                            encoder.EmitRET();
                        }
                    }
                    break;

                default:
                    throw new NotImplementedException();
            }
        }
    }
}
