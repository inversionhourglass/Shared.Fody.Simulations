using Fody;
using Mono.Cecil.Cil;
using System;
using System.Collections.Generic;
using System.Linq;

namespace Mono.Cecil
{
    public static class MonoCloneExtension
    {
        private static readonly System.Reflection.ConstructorInfo _CtorMethodDebugInformation = typeof(MethodDebugInformation).GetConstructors(System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance).Single();
        private static readonly System.Reflection.FieldInfo _FieldVariableIndex = typeof(VariableDebugInformation).GetField("index", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        private static readonly System.Reflection.FieldInfo _FieldIndexVariable = typeof(VariableIndex).GetField("variable", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);

        public static TypeDefinition Clone(this TypeDefinition typeDef, string typeName)
        {
            var clonedTypeDef = new TypeDefinition(typeDef.Namespace, typeName, typeDef.Attributes, typeDef.BaseType);

            if (typeDef.HasInterfaces)
            {
                clonedTypeDef.Interfaces.Add(typeDef.Interfaces);
            }

            if (typeDef.IsNested)
            {
                clonedTypeDef.DeclaringType = typeDef.DeclaringType;
            }

            if (typeDef.HasCustomAttributes)
            {
                clonedTypeDef.CustomAttributes.Add(typeDef.CustomAttributes);
            }

            var map = new Dictionary<object, object>();

            if (typeDef.HasGenericParameters)
            {
                var genericTypeRef = new GenericInstanceType(clonedTypeDef);
                foreach (var generic in typeDef.GenericParameters)
                {
                    var clonedGeneric = generic.Clone(clonedTypeDef);
                    clonedTypeDef.GenericParameters.Add(clonedGeneric);

                    map[generic] = clonedGeneric;

                    genericTypeRef.GenericArguments.Add(clonedGeneric);
                }
                map[clonedTypeDef] = genericTypeRef;
                map[typeDef] = genericTypeRef;
            }
            else
            {
                map[clonedTypeDef] = clonedTypeDef;
                map[typeDef] = clonedTypeDef;
            }

            if (typeDef.HasFields)
            {
                foreach (var field in typeDef.Fields)
                {
                    var fieldType = field.FieldType.Resolve() == typeDef ? (TypeReference)map[typeDef] : field.FieldType;
                    var clonedField = new FieldDefinition(field.Name, field.Attributes, fieldType);
                    clonedTypeDef.Fields.Add(clonedField);

                    map[field] = clonedField;
                }
            }

            if (typeDef.HasMethods)
            {
                var methodMap = new Dictionary<MethodDefinition, MethodDefinition>();
                foreach (var method in typeDef.Methods)
                {
                    var returnType = method.ReturnType.Resolve() == typeDef ? (TypeReference)map[typeDef] : method.ReturnType;
                    var clonedMethod = new MethodDefinition(method.Name, method.Attributes, returnType);
                    clonedTypeDef.Methods.Add(clonedMethod);
                    clonedMethod.DeclaringType = clonedTypeDef;

                    methodMap[method] = clonedMethod;
                    map[method] = clonedMethod;
                }
                foreach (var item in methodMap)
                {
                    item.Key.Clone(item.Value, map, true);
                }
            }

            if (typeDef.HasProperties)
            {
                foreach (var prop in typeDef.Properties)
                {
                    var propType = prop.PropertyType.Resolve() == typeDef ? (TypeReference)map[typeDef] : prop.PropertyType;
                    var clonedProp = new PropertyDefinition(prop.Name, prop.Attributes, propType);
                    clonedTypeDef.Properties.Add(clonedProp);

                    if (prop.SetMethod != null) clonedProp.SetMethod = (MethodDefinition)map[prop.SetMethod];
                    if (prop.GetMethod != null) clonedProp.GetMethod = (MethodDefinition)map[prop.GetMethod];
                }
            }

            if (typeDef.HasNestedTypes)
            {
                foreach (var nestedType in typeDef.NestedTypes)
                {
                    clonedTypeDef.NestedTypes.Add(nestedType.Clone(nestedType.Name));
                }
            }

            return clonedTypeDef;
        }

        public static MethodDefinition Clone(this MethodDefinition methodDef, string methodName, Dictionary<object, object>? map = null, bool cloneBody = true)
        {
            var methodAttributes = (MethodAttributes)((ushort)methodDef.Attributes & (ushort.MaxValue ^ (ushort)MethodAttributes.Public)) | MethodAttributes.Private;

            var clonedMethodDef = new MethodDefinition(methodName, methodAttributes, methodDef.ReturnType);

            clonedMethodDef.DeclaringType = methodDef.DeclaringType;
            map ??= [];
            if (!map.ContainsKey(clonedMethodDef.DeclaringType))
            {
                map[clonedMethodDef.DeclaringType] = clonedMethodDef.DeclaringType;
            }
            methodDef.Clone(clonedMethodDef, map, false, cloneBody);
            clonedMethodDef.Attributes &= ~MethodAttributes.Virtual;

            return clonedMethodDef;
        }

        public static void Clone(this MethodDefinition methodDef, MethodDefinition clonedMethodDef, Dictionary<object, object>? map, bool withOverrides, bool cloneBody = true)
        {
            clonedMethodDef.HasThis = methodDef.HasThis;
            clonedMethodDef.ExplicitThis = methodDef.ExplicitThis;
            clonedMethodDef.CallingConvention = methodDef.CallingConvention;
            clonedMethodDef.ImplAttributes = methodDef.ImplAttributes;

            if (methodDef.HasCustomAttributes)
            {
                clonedMethodDef.CustomAttributes.Add(methodDef.CustomAttributes);
            }

            if (withOverrides && methodDef.HasOverrides)
            {
                clonedMethodDef.Overrides.Add(methodDef.Overrides);
            }

            map ??= [];

            if (methodDef.HasGenericParameters)
            {
                foreach (var generic in methodDef.GenericParameters)
                {
                    var clonedGeneric = generic.Clone(clonedMethodDef);
                    clonedMethodDef.GenericParameters.Add(clonedGeneric);

                    map[generic] = clonedGeneric;
                }
            }

            if (methodDef.HasParameters)
            {
                foreach (var parameterDef in methodDef.Parameters)
                {
                    var clonedParameterDef = parameterDef.Clone(map);
                    clonedMethodDef.Parameters.Add(clonedParameterDef);

                    map[parameterDef] = clonedParameterDef;
                }
            }

            // 将返回值、参数与泛型约束中引用的原泛型参数统一重映射到克隆后的泛型参数，
            // 避免克隆方法的签名仍引用原方法的 GenericParameter（Owner 指向原方法），
            // 导致后续按 Owner/实例比较泛型参数的织入逻辑出错。
            clonedMethodDef.ReturnType = RemapTypeReference(methodDef.ReturnType, map);
            for (var i = 0; i < clonedMethodDef.Parameters.Count; i++)
            {
                clonedMethodDef.Parameters[i].ParameterType = RemapTypeReference(methodDef.Parameters[i].ParameterType, map);
            }
            RemapGenericParameterConstraints(clonedMethodDef.GenericParameters, map);

            if (!cloneBody) return;

            if (methodDef.Body.HasVariables)
            {
                foreach (var variable in methodDef.Body.Variables)
                {
                    TypeReference variableType;
                    if (variable.VariableType.Resolve() == methodDef.DeclaringType && methodDef.DeclaringType != clonedMethodDef.DeclaringType)
                    {
                        variableType = (TypeReference)map[clonedMethodDef.DeclaringType];
                    }
                    else
                    {
                        variableType = RemapTypeReference(variable.VariableType, map);
                    }
                    var clonedVariable = new VariableDefinition(variableType);
                    clonedMethodDef.Body.Variables.Add(clonedVariable);

                    map[variable] = clonedVariable;
                }
            }

            var instructionMap = new Dictionary<Instruction, Instruction>();
            var offsetMap = new Dictionary<int, Instruction>();
            var brs = new List<Instruction>();
            foreach (var instruction in methodDef.Body.Instructions)
            {
                var cloned = instruction.Clone();
                clonedMethodDef.Body.Instructions.Add(cloned);

                instructionMap[instruction] = cloned;
                offsetMap[instruction.Offset] = cloned;
                var operand = cloned.Operand;
                if (cloned.Operand == null) continue;

                if (map.TryGetValue(operand, out var value))
                {
                    cloned.Operand = value;
                }
                else if (operand is Instruction)
                {
                    brs.Add(cloned);
                }
                else if (operand is FieldReference fieldRef && map.TryGetValue(fieldRef.Resolve(), out var fdObj))
                {
                    var fd = (FieldDefinition)fdObj;
                    var fr = new FieldReference(fd.Name, fd.FieldType, (TypeReference)map[fd.DeclaringType]);
                    cloned.Operand = fr;
                }
                else if (operand is FieldReference unmappedFieldRef)
                {
                    var remappedDeclaringType = RemapTypeReference(unmappedFieldRef.DeclaringType, map);
                    if (!ReferenceEquals(remappedDeclaringType, unmappedFieldRef.DeclaringType))
                    {
                        cloned.Operand = new FieldReference(unmappedFieldRef.Name, unmappedFieldRef.FieldType, remappedDeclaringType);
                    }
                }
                else if (operand is TypeReference opTypeRef)
                {
                    var remappedOpType = RemapTypeReference(opTypeRef, map);
                    if (!ReferenceEquals(remappedOpType, opTypeRef))
                    {
                        cloned.Operand = remappedOpType;
                    }
                }
                else if (operand is MethodReference mr)
                {
                    var mdd = mr.Resolve();
                    if (mdd != null && map.TryGetValue(mdd, out var mdObj))
                    {
                        if (!map.TryGetValue(mr.DeclaringType.Resolve(), out var trObj)) throw new NotImplementedException("MonoCloneExtensions -> MethodDefinition -> MethodReference");

                        var md = (MethodDefinition)mdObj;
                        cloned.Operand = md.WithGenericDeclaringType((TypeReference)trObj);
                    }
                    else if (mr is GenericInstanceMethod gim && gim.GenericArguments.Any(x => x.Resolve() == methodDef.DeclaringType) && clonedMethodDef.DeclaringType != methodDef.DeclaringType)
                    {
                        var tr = (TypeReference)map[clonedMethodDef.DeclaringType];
                        var generics = gim.GenericArguments.Select(x => x.Resolve() == methodDef.DeclaringType ? tr : RemapTypeReference(x, map)).ToArray();
                        mr = gim.Resolve().ImportInto(methodDef.Module);
                        if (gim.DeclaringType is GenericInstanceType git)
                        {
                            mr = mr.WithGenericDeclaringType(RemapTypeReference(git, map));
                        }
                        cloned.Operand = mr.WithGenerics(generics);
                    }
                    else if (mr is GenericInstanceMethod gim2)
                    {
                        var remappedDeclaringType = RemapTypeReference(gim2.ElementMethod.DeclaringType, map);
                        var anyChanged = !ReferenceEquals(remappedDeclaringType, gim2.ElementMethod.DeclaringType);
                        var remappedArgs = new TypeReference[gim2.GenericArguments.Count];
                        for (var i = 0; i < gim2.GenericArguments.Count; i++)
                        {
                            var origArg = gim2.GenericArguments[i];
                            var remappedArg = RemapTypeReference(origArg, map);
                            remappedArgs[i] = remappedArg;
                            if (!ReferenceEquals(remappedArg, origArg)) anyChanged = true;
                        }
                        if (anyChanged)
                        {
                            var elementMethod = ReferenceEquals(remappedDeclaringType, gim2.ElementMethod.DeclaringType)
                                ? gim2.ElementMethod
                                : gim2.ElementMethod.WithGenericDeclaringType(remappedDeclaringType);
                            var newGim = new GenericInstanceMethod(elementMethod);
                            foreach (var arg in remappedArgs)
                            {
                                newGim.GenericArguments.Add(arg);
                            }
                            cloned.Operand = newGim;
                        }
                    }
                    else if (mr.DeclaringType is GenericInstanceType git2)
                    {
                        var remappedDeclaringType = RemapTypeReference(git2, map);
                        if (!ReferenceEquals(remappedDeclaringType, git2))
                        {
                            cloned.Operand = mr.WithGenericDeclaringType(remappedDeclaringType);
                        }
                    }
                    //else if (mr.DeclaringType is GenericInstanceType git && git.GenericArguments.Any(x => map.ContainsKey(x)))
                    //{
                    //    var gitt = new GenericInstanceType(git.ElementType);
                    //    foreach (var ga in git.GenericArguments)
                    //    {
                    //        if (!map.TryGetValue(ga, out var obj))
                    //        {
                    //            obj = ga;
                    //        }
                    //        gitt.GenericArguments.Add((TypeReference)obj);
                    //    }
                    //    cloned.Operand = mr.WithGenericDeclaringType(gitt);
                    //}
                }
            }
            foreach (var br in brs)
            {
                br.Operand = instructionMap[(Instruction)br.Operand];
            }

            foreach (var handler in methodDef.Body.ExceptionHandlers)
            {
                var catchType = handler.CatchType == null ? null : RemapTypeReference(handler.CatchType, map);
                clonedMethodDef.Body.ExceptionHandlers.Add(new ExceptionHandler(handler.HandlerType)
                {
                    CatchType = catchType,
                    TryStart = instructionMap[handler.TryStart],
                    TryEnd = instructionMap[handler.TryEnd],
                    FilterStart = handler.FilterStart == null ? null : instructionMap[handler.FilterStart],
                    HandlerStart = instructionMap[handler.HandlerStart],
                    HandlerEnd = handler.HandlerEnd == null ? null : instructionMap[handler.HandlerEnd]
                });
            }

            clonedMethodDef.Body.InitLocals = methodDef.Body.InitLocals;
            clonedMethodDef.Body.MaxStackSize = methodDef.Body.MaxStackSize;

            clonedMethodDef.DebugInformation = (MethodDebugInformation)_CtorMethodDebugInformation.Invoke([clonedMethodDef]);
            foreach (var point in methodDef.DebugInformation.SequencePoints)
            {
                var clonedPoint = new SequencePoint(offsetMap[point.Offset], point.Document)
                {
                    StartLine = point.StartLine,
                    StartColumn = point.StartColumn,
                    EndLine = point.EndLine,
                    EndColumn = point.EndColumn
                };
                clonedMethodDef.DebugInformation.SequencePoints.Add(clonedPoint);
            }
            clonedMethodDef.DebugInformation.Scope = methodDef.DebugInformation.Scope.Clone(offsetMap, map);
            foreach (var debugInfo in methodDef.CustomDebugInformations)
            {
                clonedMethodDef.CustomDebugInformations.Add(debugInfo.Clone(offsetMap, map));
            }
        }

        public static GenericParameter Clone(this GenericParameter genericParameter, IGenericParameterProvider provider)
        {
            var cloned = new GenericParameter(genericParameter.Name, provider)
            {
                Attributes = genericParameter.Attributes
            };

            if (genericParameter.HasCustomAttributes)
            {
                cloned.CustomAttributes.Add(genericParameter.CustomAttributes);
            }
            if (genericParameter.HasConstraints)
            {
                // 克隆约束而不是与原泛型参数共享同一个 GenericParameterConstraint 实例，
                // 避免后续 RemapGenericParameterConstraints 原地修改 ConstraintType 时
                // 把原方法的泛型约束也一并改掉。
                foreach (var constraint in genericParameter.Constraints)
                {
                    var clonedConstraint = new GenericParameterConstraint(constraint.ConstraintType);
                    if (constraint.HasCustomAttributes)
                    {
                        clonedConstraint.CustomAttributes.Add(constraint.CustomAttributes);
                    }
                    cloned.Constraints.Add(clonedConstraint);
                }
            }

            return cloned;
        }

        public static ParameterDefinition Clone(this ParameterDefinition parameterDef, Dictionary<object, object> map)
        {
            var parameterTypeRef = parameterDef.ParameterType;
            var isByReference = parameterTypeRef.IsByReference; // out or ref parameter
            if (isByReference)
            {
                parameterTypeRef = ((ByReferenceType)parameterTypeRef).ElementType;
            }
            if (parameterTypeRef.IsGenericParameter && map.TryGetValue(parameterTypeRef, out var mapTo))
            {
                if (mapTo is not TypeReference mappedTypeRef)
                {
                    throw new FodyWeavingException(
                        $"Failed to clone parameter {parameterDef.Name} of method {parameterDef.Method}: " +
                        $"the generic parameter {parameterTypeRef} is mapped to an unexpected object of type {mapTo.GetType()}.");
                }
                parameterTypeRef = mappedTypeRef;
            }
            if (isByReference)
            {
                parameterTypeRef = new ByReferenceType(parameterTypeRef);
                map[parameterDef.ParameterType] = parameterTypeRef;
            }

            return parameterDef.Clone(parameterTypeRef);
        }

        public static ParameterDefinition Clone(this ParameterDefinition parameterDef, TypeReference parameterTypeRef)
        {
            var clonedParameterDef = new ParameterDefinition(parameterDef.Name, parameterDef.Attributes, parameterTypeRef);
            CopyMetadata(parameterDef, clonedParameterDef);
            return clonedParameterDef;
        }

        private static void CopyMetadata(ParameterDefinition source, ParameterDefinition target)
        {
            target.IsIn = source.IsIn;
            target.IsOut = source.IsOut;
            target.IsOptional = source.IsOptional;
            target.HasDefault = source.HasDefault;
            if (source.HasConstant)
            {
                target.Constant = source.Constant;
            }
            if (source.HasMarshalInfo)
            {
                target.MarshalInfo = source.MarshalInfo;
            }
            if (source.HasCustomAttributes)
            {
                target.CustomAttributes.Add(source.CustomAttributes);
            }
        }

        private static void RemapGenericParameterConstraints(IEnumerable<GenericParameter> genericParameters, Dictionary<object, object> map)
        {
            foreach (var genericParameter in genericParameters)
            {
                if (!genericParameter.HasConstraints) continue;
                for (var i = 0; i < genericParameter.Constraints.Count; i++)
                {
                    var constraint = genericParameter.Constraints[i];
                    constraint.ConstraintType = RemapTypeReference(constraint.ConstraintType, map);
                }
            }
        }

        private static TypeReference RemapTypeReference(TypeReference typeReference, Dictionary<object, object> map)
        {
            if (map.TryGetValue(typeReference, out var mappedType) && mappedType is TypeReference typeRef)
            {
                return typeRef;
            }
            if (typeReference is ByReferenceType byReferenceType)
            {
                var remapped = RemapTypeReference(byReferenceType.ElementType, map);
                return ReferenceEquals(remapped, byReferenceType.ElementType) ? typeReference : new ByReferenceType(remapped);
            }
            if (typeReference is PointerType pointerType)
            {
                var remapped = RemapTypeReference(pointerType.ElementType, map);
                return ReferenceEquals(remapped, pointerType.ElementType) ? typeReference : new PointerType(remapped);
            }
            if (typeReference is PinnedType pinnedType)
            {
                var remapped = RemapTypeReference(pinnedType.ElementType, map);
                return ReferenceEquals(remapped, pinnedType.ElementType) ? typeReference : new PinnedType(remapped);
            }
            if (typeReference is SentinelType sentinelType)
            {
                var remapped = RemapTypeReference(sentinelType.ElementType, map);
                return ReferenceEquals(remapped, sentinelType.ElementType) ? typeReference : new SentinelType(remapped);
            }
            if (typeReference is ArrayType arrayType)
            {
                var remappedElementType = RemapTypeReference(arrayType.ElementType, map);
                if (ReferenceEquals(remappedElementType, arrayType.ElementType)) return typeReference;
                var remappedArray = new ArrayType(remappedElementType, arrayType.Rank);
                if (arrayType.Dimensions.Count > 0)
                {
                    remappedArray.Dimensions.Clear();
                    foreach (var dimension in arrayType.Dimensions)
                    {
                        remappedArray.Dimensions.Add(new ArrayDimension(dimension.LowerBound, dimension.UpperBound));
                    }
                }
                return remappedArray;
            }
            if (typeReference is GenericInstanceType genericInstanceType)
            {
                var remappedElementType = genericInstanceType.ElementType;
                if (map.TryGetValue(remappedElementType, out var mappedElement) && mappedElement is TypeReference mappedElementRef)
                {
                    remappedElementType = mappedElementRef is GenericInstanceType mappedGit ? mappedGit.ElementType : mappedElementRef;
                }
                var anyChanged = !ReferenceEquals(remappedElementType, genericInstanceType.ElementType);
                var remappedArgs = new TypeReference[genericInstanceType.GenericArguments.Count];
                for (var i = 0; i < genericInstanceType.GenericArguments.Count; i++)
                {
                    var origArg = genericInstanceType.GenericArguments[i];
                    var remappedArg = RemapTypeReference(origArg, map);
                    remappedArgs[i] = remappedArg;
                    if (!ReferenceEquals(remappedArg, origArg)) anyChanged = true;
                }
                if (!anyChanged) return typeReference;
                var remappedGenericInstance = new GenericInstanceType(remappedElementType);
                foreach (var genericArgument in remappedArgs)
                {
                    remappedGenericInstance.GenericArguments.Add(genericArgument);
                }
                return remappedGenericInstance;
            }
            if (typeReference is OptionalModifierType optionalModifierType)
            {
                var remappedMod = RemapTypeReference(optionalModifierType.ModifierType, map);
                var remappedElem = RemapTypeReference(optionalModifierType.ElementType, map);
                if (ReferenceEquals(remappedMod, optionalModifierType.ModifierType) && ReferenceEquals(remappedElem, optionalModifierType.ElementType)) return typeReference;
                return new OptionalModifierType(remappedMod, remappedElem);
            }
            if (typeReference is RequiredModifierType requiredModifierType)
            {
                var remappedMod = RemapTypeReference(requiredModifierType.ModifierType, map);
                var remappedElem = RemapTypeReference(requiredModifierType.ElementType, map);
                if (ReferenceEquals(remappedMod, requiredModifierType.ModifierType) && ReferenceEquals(remappedElem, requiredModifierType.ElementType)) return typeReference;
                return new RequiredModifierType(remappedMod, remappedElem);
            }
            return typeReference;
        }

        public static ScopeDebugInformation? Clone(this ScopeDebugInformation? scope, Dictionary<int, Instruction> offsetMap, Dictionary<object, object> variableMap)
        {
            if (scope == null) return null;

            var start = scope.Start.IsEndOfMethod ? null : offsetMap[scope.Start.Offset];
            var end = scope.End.IsEndOfMethod ? null : offsetMap[scope.End.Offset];
            var clonedScope = new ScopeDebugInformation(start, end);
            clonedScope.Import = scope.Import;
            foreach (var constant in scope.Constants)
            {
                clonedScope.Constants.Add(constant);
            }
            foreach (var variable in scope.Variables)
            {
                var index = _FieldVariableIndex.GetValue(variable);
                var variableDef = _FieldIndexVariable.GetValue(index);
                clonedScope.Variables.Add(new VariableDebugInformation((VariableDefinition)variableMap[variableDef], variable.Name));
            }
            foreach (var childScope in scope.Scopes)
            {
                clonedScope.Scopes.Add(childScope.Clone(offsetMap, variableMap));
            }

            return clonedScope;
        }

        public static CustomDebugInformation? Clone(this CustomDebugInformation? debugInfo, Dictionary<int, Instruction> offsetMap, Dictionary<object, object> compositeMap)
        {
            if (debugInfo == null) return null;

            if (debugInfo is BinaryCustomDebugInformation) return debugInfo;

            if (debugInfo is AsyncMethodBodyDebugInformation ambdi)
            {
                var offset = ambdi.CatchHandler.Offset;
                var asyncDebugInfo = offset == -1 ? new AsyncMethodBodyDebugInformation() : new AsyncMethodBodyDebugInformation(offsetMap[offset]);
                foreach (var rm in ambdi.ResumeMethods)
                {
                    if (!compositeMap.TryGetValue(rm, out var value) || value is not MethodDefinition mm)
                    {
                        mm = rm;
                    }
                    asyncDebugInfo.ResumeMethods.Add(mm);
                }
                foreach (var resume in ambdi.Resumes)
                {
                    asyncDebugInfo.Resumes.Add(new InstructionOffset(offsetMap[resume.Offset]));
                }
                foreach (var @yield in ambdi.Yields)
                {
                    asyncDebugInfo.Yields.Add(new InstructionOffset(offsetMap[yield.Offset]));
                }

                return asyncDebugInfo;
            }

            if (debugInfo is StateMachineScopeDebugInformation smsdi)
            {
                var stateMachineDebugInfo = new StateMachineScopeDebugInformation();

                foreach (var scope in smsdi.Scopes)
                {
                    stateMachineDebugInfo.Scopes.Add(new StateMachineScope(offsetMap[scope.Start.Offset], scope.End.IsEndOfMethod ? null : offsetMap[scope.End.Offset]));
                }

                return stateMachineDebugInfo;
            }

            throw new NotImplementedException($"Unrecognized CustomeDebugInformation type -> {debugInfo.GetType()}");
        }
    }
}
