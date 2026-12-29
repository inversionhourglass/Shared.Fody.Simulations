using Mono.Cecil;
using Mono.Cecil.Cil;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;

namespace Fody.Simulations.PlainValues
{
    [DebuggerDisplay("{methodDef}")]
    public class SystemMethodBase(MethodDefinition methodDef, TypeDefinition? stateMachineTypeDef, SimulationModuleWeaver moduleWeaver, bool closed = false) : PlainValueSimulation(moduleWeaver)
    {
        public override TypeSimulation Type => ModuleWeaver._simulations.MethodBase;

        public override IList<Instruction> Load()
        {
            if (closed)
            {
                var (closedMethodRef, closedDeclaringTypeRef) = ResolveClosedMethodReference(methodDef, stateMachineTypeDef);
                return [
                    Instruction.Create(OpCodes.Ldtoken, closedMethodRef),
                    Instruction.Create(OpCodes.Ldtoken, closedDeclaringTypeRef),
                    Instruction.Create(OpCodes.Call, ModuleWeaver._mGetMethodFromHandleRef)
                ];
            }

            var methodRef = ResolveOpenMethodReference(methodDef, stateMachineTypeDef);

            // 使用 ldtoken 直接加载目标方法的 token，不依赖运行时当前执行上下文。
            // 对于 async/iterator 状态机，这段 IL 会被织入到 MoveNext 中，如果使用
            // MethodBase.GetCurrentMethod() 会得到 MoveNext 而非原始方法。
            if (methodDef.HasGenericParameters && stateMachineTypeDef != null)
            {
                // 状态机中为了规避 Mono JIT 对未实例化泛型方法定义 ldtoken 的断言失败，
                // 上面加载的是已实例化 token（GenericInstanceMethod）。此处一次性转为泛型方法定义，
                // 保持 closed == false 时对外始终返回开放泛型方法定义的语义一致。
                return [
                    Instruction.Create(OpCodes.Ldtoken, methodRef),
                    Instruction.Create(OpCodes.Ldtoken, methodRef.DeclaringType),
                    Instruction.Create(OpCodes.Call, ModuleWeaver._mGetMethodFromHandleRef),
                    Instruction.Create(OpCodes.Castclass, ModuleWeaver._tMethodInfoRef),
                    Instruction.Create(OpCodes.Callvirt, ModuleWeaver._mGetGenericMethodDefinitionRef)
                ];
            }

            return [
                Instruction.Create(OpCodes.Ldtoken, methodRef),
                Instruction.Create(OpCodes.Ldtoken, methodRef.DeclaringType),
                Instruction.Create(OpCodes.Call, ModuleWeaver._mGetMethodFromHandleRef)
            ];
        }

        /// <summary>
        /// 解析用于 ldtoken 的开放方法引用。
        /// </summary>
        /// <remarks>
        /// 在 async/iterator 状态机的 MoveNext 中，如果直接对原始泛型方法定义使用 ldtoken，
        /// Mono JIT 会因为无法建立方法级泛型参数实例而断言失败（method-to-ir.c:2467）。
        /// 因此需要将方法级泛型参数映射到状态机类型级泛型参数，构造一个已实例化的方法 token。
        /// </remarks>
        private static MethodReference ResolveOpenMethodReference(MethodDefinition methodDef, TypeDefinition? stateMachineTypeDef)
        {
            if (!methodDef.HasGenericParameters)
                return methodDef;

            // 不在状态机中时，直接使用方法定义（非状态机内的泛型方法不存在泛型上下文冲突）。
            if (stateMachineTypeDef == null)
                return methodDef;

            var declaringCount = methodDef.DeclaringType.GenericParameters.Count;
            if (!stateMachineTypeDef.HasGenericParameters ||
                stateMachineTypeDef.GenericParameters.Count < declaringCount + methodDef.GenericParameters.Count)
            {
                throw new FodyWeavingException(
                    $"Cannot construct an instantiated token for generic method {methodDef} in state machine {stateMachineTypeDef}: " +
                    $"the state machine type does not have enough generic parameters.");
            }

            // 状态机的泛型参数布局为 [声明类型的泛型参数..., 方法级泛型参数...]，
            // 跳过声明类型继承来的泛型参数后，优先按名称匹配方法级泛型参数，并回退到位置索引。
            var methodScopeGenerics = stateMachineTypeDef.GenericParameters.Skip(declaringCount).ToArray();
            var instantiated = new GenericInstanceMethod(methodDef);
            foreach (var methodGp in methodDef.GenericParameters)
            {
                var typeGp = methodScopeGenerics.SingleOrDefault(x => x.Name == methodGp.Name)
                    ?? methodScopeGenerics[methodGp.Position];
                instantiated.GenericArguments.Add(typeGp);
            }

            return instantiated;
        }

        /// <summary>
        /// 解析用于 ldtoken 的完全闭合方法引用与闭合声明类型引用（同时闭合类级与方法级泛型参数）。
        /// </summary>
        private static (MethodReference MethodRef, TypeReference DeclaringTypeRef) ResolveClosedMethodReference(MethodDefinition methodDef, TypeDefinition? stateMachineTypeDef)
        {
            var declaringTypeDef = methodDef.DeclaringType;
            TypeReference declaringTypeRef;

            if (declaringTypeDef.HasGenericParameters)
            {
                var git = new GenericInstanceType(declaringTypeDef);
                if (stateMachineTypeDef != null)
                {
                    if (stateMachineTypeDef.GenericParameters.Count < declaringTypeDef.GenericParameters.Count)
                    {
                        throw new FodyWeavingException(
                            $"Cannot construct closed declaring type token for {methodDef} in state machine {stateMachineTypeDef}: " +
                            $"the state machine type does not have enough generic parameters.", methodDef);
                    }
                    for (var i = 0; i < declaringTypeDef.GenericParameters.Count; i++)
                    {
                        git.GenericArguments.Add(stateMachineTypeDef.GenericParameters[i]);
                    }
                }
                else
                {
                    foreach (var gp in declaringTypeDef.GenericParameters)
                    {
                        git.GenericArguments.Add(gp);
                    }
                }
                declaringTypeRef = git;
            }
            else
            {
                declaringTypeRef = declaringTypeDef;
            }

            MethodReference methodRef = declaringTypeDef.HasGenericParameters
                ? methodDef.WithGenericDeclaringType(declaringTypeRef)
                : methodDef;

            if (methodDef.HasGenericParameters)
            {
                var gim = new GenericInstanceMethod(methodRef);
                if (stateMachineTypeDef != null)
                {
                    var declaringCount = declaringTypeDef.GenericParameters.Count;
                    if (stateMachineTypeDef.GenericParameters.Count < declaringCount + methodDef.GenericParameters.Count)
                    {
                        throw new FodyWeavingException(
                            $"Cannot construct closed method token for {methodDef} in state machine {stateMachineTypeDef}: " +
                            $"the state machine type does not have enough generic parameters.", methodDef);
                    }
                    var methodScopeGenerics = stateMachineTypeDef.GenericParameters.Skip(declaringCount).ToArray();
                    foreach (var methodGp in methodDef.GenericParameters)
                    {
                        var matched = methodScopeGenerics.SingleOrDefault(x => x.Name == methodGp.Name)
                            ?? methodScopeGenerics[methodGp.Position];
                        gim.GenericArguments.Add(matched);
                    }
                }
                else
                {
                    foreach (var gp in methodDef.GenericParameters)
                    {
                        gim.GenericArguments.Add(gp);
                    }
                }
                methodRef = gim;
            }

            return (methodRef, declaringTypeRef);
        }
    }
}
