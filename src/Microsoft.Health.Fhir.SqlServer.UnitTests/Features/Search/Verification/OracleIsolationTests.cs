// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.Test.Utilities;
using Xunit;

namespace Microsoft.Health.Fhir.SqlServer.UnitTests.Features.Search.Verification;

/// <summary>Inspects field and method signatures, locals and IL, including generated closures.</summary>
[Trait(Traits.OwningTeam, OwningTeam.Fhir)]
[Trait(Traits.Category, Categories.Search)]
public class OracleIsolationTests
{
    private const BindingFlags Members = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly;
    private static readonly Dictionary<short, OpCode> Codes = typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static)
        .Select(field => (OpCode)field.GetValue(null)).ToDictionary(code => code.Value);

    /// <summary>Neither independent computation can call the compiler, even through a generated lambda.</summary>
    [Fact]
    public void GivenIndependentOracles_WhenReadingTheirIL_ThenTheyDoNotDependOnTheCompiler()
    {
        foreach (var oracle in new[] { typeof(FhirSearchReferenceOracle), typeof(ScriptDomSqlEvaluator) })
        {
            var references = References(oracle).SelectMany(Expand).Distinct().ToArray();
            Assert.Contains(typeof(string), references);
            Assert.DoesNotContain(references, t => t.Namespace?.StartsWith("Microsoft.Health.Fhir.SqlServer.Features.Search", StringComparison.Ordinal) == true);
        }
    }

    private static IEnumerable<Type> Expand(Type type)
    {
        yield return type;
        foreach (var argument in type.GetGenericArguments().SelectMany(Expand))
        {
            yield return argument;
        }

        if (type.HasElementType)
        {
            foreach (var element in Expand(type.GetElementType()))
            {
                yield return element;
            }
        }
    }

    private static IEnumerable<Type> References(Type type)
    {
        foreach (var nested in type.GetNestedTypes(Members).SelectMany(References))
        {
            yield return nested;
        }

        foreach (var field in type.GetFields(Members))
        {
            yield return field.FieldType;
        }

        foreach (var method in type.GetMethods(Members).Cast<MethodBase>().Concat(type.GetConstructors(Members)))
        {
            if (method is MethodInfo info)
            {
                yield return info.ReturnType;
            }

            foreach (var parameter in method.GetParameters())
            {
                yield return parameter.ParameterType;
            }

            if (method.GetMethodBody() is not MethodBody body)
            {
                continue;
            }

            foreach (var local in body.LocalVariables)
            {
                yield return local.LocalType;
            }

            var il = body.GetILAsByteArray();
            for (int index = 0; index < il.Length;)
            {
                short opcode = il[index++];
                if (opcode == 0xfe)
                {
                    opcode = unchecked((short)(0xfe00 | il[index++]));
                }

                var operand = Codes[opcode].OperandType;
                if (operand is OperandType.InlineMethod or OperandType.InlineField or OperandType.InlineTok or OperandType.InlineType)
                {
                    var member = method.Module.ResolveMember(BitConverter.ToInt32(il, index), type.GetGenericArguments(), method.IsGenericMethod ? method.GetGenericArguments() : null);
                    yield return member as Type ?? member.DeclaringType;
                    if (member is MethodInfo { IsGenericMethod: true } generic)
                    {
                        foreach (var argument in generic.GetGenericArguments())
                        {
                            yield return argument;
                        }
                    }
                }

                index += operand switch
                {
                    OperandType.InlineNone => 0,
                    OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
                    OperandType.InlineVar => 2,
                    OperandType.InlineI8 or OperandType.InlineR => 8,
                    OperandType.InlineSwitch => 4 + (4 * BitConverter.ToInt32(il, index)),
                    _ => 4,
                };
            }
        }
    }
}
