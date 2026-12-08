// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Ignixa.Abstractions;
using Microsoft.Health.Fhir.Ignixa.Features.Persistence;

namespace Microsoft.Health.Fhir.Ignixa.Features.Search
{
    /// <summary>
    /// Zero-DOM <see cref="IElement"/> backed directly by <see cref="System.Text.Json.JsonElement"/>
    /// and <see cref="IFhirSchemaProvider"/>. Implements <see cref="IReadOnlyList{IElement}"/> of
    /// length 1 so single-valued <see cref="Children"/> calls return <c>this</c> with zero array allocation.
    /// </summary>
    internal sealed class JsonElementElement : IElement, IReadOnlyList<IElement>
    {
        private static readonly object BoxedTrue = true;
        private static readonly object BoxedFalse = false;
        private static readonly ConditionalWeakTable<IFhirSchemaProvider, ConcurrentDictionary<string, TypeChildIndex>> SchemaCache = new();

        private readonly JsonElement _element;
        private readonly JsonElement _shadow;
        private readonly IFhirSchemaProvider _schema;
        private readonly IType _type;
        private readonly string _name;
        private readonly string _instanceType;
        private readonly string _parentLocation;
        private readonly int _arrayIndex;
        private readonly string _lastUpdatedOverride;
        private readonly string _versionIdOverride;
        private readonly bool _isRoot;
        private readonly bool _isMetaOverrideNode;
        private readonly string _syntheticPrimitiveText;
        private TypeChildIndex _childIndex;
        private string _location;
        private object _cachedValue;
        private bool _valueComputed;

        public JsonElementElement(
            JsonElement root,
            string resourceType,
            IFhirSchemaProvider schema,
            string lastUpdatedOverride = null,
            string versionIdOverride = null)
        {
            _element = root;
            _shadow = default;
            _schema = schema;
            _type = schema.GetTypeDefinition(resourceType);
            _name = resourceType;
            _instanceType = resourceType;
            _parentLocation = null;
            _arrayIndex = -1;
            _location = resourceType;
            _lastUpdatedOverride = lastUpdatedOverride;
            _versionIdOverride = versionIdOverride;
            _isRoot = true;
            _isMetaOverrideNode = false;
            _childIndex = _type is not null ? GetTypeChildIndex(schema, _type) : null;
        }

        private JsonElementElement(
            JsonElement element,
            JsonElement shadow,
            IFhirSchemaProvider schema,
            IType type,
            string name,
            string instanceType,
            string parentLocation,
            int arrayIndex,
            string lastUpdatedOverride = null,
            string versionIdOverride = null,
            bool isMetaOverrideNode = false,
            string syntheticPrimitiveText = null,
            TypeChildIndex childIndex = null)
        {
            _element = element;
            _shadow = shadow;
            _schema = schema;
            _type = type;
            _name = name;
            _instanceType = instanceType;
            _parentLocation = parentLocation;
            _arrayIndex = arrayIndex;
            _lastUpdatedOverride = lastUpdatedOverride;
            _versionIdOverride = versionIdOverride;
            _isRoot = false;
            _isMetaOverrideNode = isMetaOverrideNode;
            _syntheticPrimitiveText = syntheticPrimitiveText;
            _childIndex = childIndex;
        }

        public string Name => _name;

        public string InstanceType => _instanceType;

        public IType Type => _type;

        public string Location => _location ??= _arrayIndex >= 0
            ? $"{_parentLocation}.{_name}[{_arrayIndex}]"
            : $"{_parentLocation}.{_name}";

        public bool HasPrimitiveValue =>
            _syntheticPrimitiveText != null
            || _element.ValueKind is JsonValueKind.String or JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False;

        public object Value
        {
            get
            {
                if (!_valueComputed)
                {
                    _cachedValue = ComputeValue();
                    _valueComputed = true;
                }

                return _cachedValue;
            }
        }

        // Single-element IReadOnlyList<IElement> avoids allocating a 1-element array for scalar children.
        int IReadOnlyCollection<IElement>.Count => 1;

        IElement IReadOnlyList<IElement>.this[int index] => index == 0 ? this : throw new ArgumentOutOfRangeException(nameof(index));

        IEnumerator<IElement> IEnumerable<IElement>.GetEnumerator()
        {
            yield return this;
        }

        IEnumerator IEnumerable.GetEnumerator()
        {
            yield return this;
        }

        public T Meta<T>()
            where T : class => null;

        public IReadOnlyList<IElement> Children(string name = null)
        {
            if (_syntheticPrimitiveText != null)
            {
                return Array.Empty<IElement>();
            }

            if (_isMetaOverrideNode)
            {
                return GetMetaChildren(name);
            }

            JsonElement container = _element.ValueKind == JsonValueKind.Object
                ? _element
                : (_shadow.ValueKind == JsonValueKind.Object ? _shadow : default);

            if (container.ValueKind != JsonValueKind.Object || _type is null)
            {
                return Array.Empty<IElement>();
            }

            TypeChildIndex index = _childIndex ??= GetTypeChildIndex(_schema, _type);

            if (name != null)
            {
                return GetNamedChildren(container, index, name);
            }

            return GetAllChildren(container, index);
        }

        private IReadOnlyList<IElement> GetNamedChildren(JsonElement container, TypeChildIndex index, string name)
        {
            if (_isRoot && string.Equals(name, "meta", StringComparison.Ordinal) && (_lastUpdatedOverride != null || _versionIdOverride != null))
            {
                container.TryGetProperty("meta", out JsonElement metaVal);
                IType metaType = index.ByName.TryGetValue("meta", out ChildMeta cm) ? cm.Target : _schema.GetTypeDefinition("Meta");
                return new JsonElementElement(
                    metaVal,
                    default,
                    _schema,
                    metaType,
                    "meta",
                    metaType?.Info.Name ?? "Meta",
                    Location,
                    -1,
                    _lastUpdatedOverride,
                    _versionIdOverride,
                    isMetaOverrideNode: true);
            }

            if (index.ByName.TryGetValue(name, out ChildMeta meta))
            {
                if (meta.Choices is not null)
                {
                    if (meta.Choices.Length > 12)
                    {
                        return GetLargeChoiceChildren(container, index, name);
                    }

                    for (int i = 0; i < meta.Choices.Length; i++)
                    {
                        ChoiceEntry ce = meta.Choices[i];
                        bool hasV = container.TryGetProperty(ce.ConcreteNameUtf8, out JsonElement v);
                        JsonElement s = default;
                        bool hasS = ce.ShadowNameUtf8 != null && container.TryGetProperty(ce.ShadowNameUtf8, out s);
                        if (hasV || hasS)
                        {
                            TypeChildIndex childIndex = ce.TargetChildIndex ??= ce.Target.Info.IsPrimitive ? null : GetTypeChildIndex(_schema, ce.Target);
                            return MaterializeProperty(ce.ConcreteName, ce.Target, hasV ? v : default, hasS ? s : default, childIndex);
                        }
                    }

                    return Array.Empty<IElement>();
                }

                bool hasVal = container.TryGetProperty(name, out JsonElement val);
                JsonElement shadow = default;
                bool hasShadow = meta.ShadowName != null && container.TryGetProperty(meta.ShadowName, out shadow);
                if (!hasVal && !hasShadow)
                {
                    return Array.Empty<IElement>();
                }

                TypeChildIndex targetChildIndex = meta.TargetChildIndex ??= meta.Target.Info.IsPrimitive ? null : GetTypeChildIndex(_schema, meta.Target);
                return MaterializeProperty(name, meta.Target, hasVal ? val : default, hasShadow ? shadow : default, targetChildIndex);
            }

            // Also support direct concrete choice name lookups (e.g. Children("valueQuantity")).
            if (index.ByConcreteChoice.TryGetValue(name, out ChoiceEntry directChoice))
            {
                bool hasV = container.TryGetProperty(directChoice.ConcreteNameUtf8, out JsonElement v);
                JsonElement s = default;
                bool hasS = directChoice.ShadowNameUtf8 != null && container.TryGetProperty(directChoice.ShadowNameUtf8, out s);
                if (!hasV && !hasS)
                {
                    return Array.Empty<IElement>();
                }

                TypeChildIndex directChildIndex = directChoice.TargetChildIndex ??= directChoice.Target.Info.IsPrimitive ? null : GetTypeChildIndex(_schema, directChoice.Target);
                return MaterializeProperty(directChoice.ConcreteName, directChoice.Target, hasV ? v : default, hasS ? s : default, directChildIndex);
            }

            return Array.Empty<IElement>();
        }

        private IReadOnlyList<IElement> GetLargeChoiceChildren(JsonElement container, TypeChildIndex index, string choiceGroupName)
        {
            byte[][] skipUtf8 = index.NonChoicePropertyNamesUtf8;
            ChoiceEntry matched = null;
            JsonElement val = default;
            JsonElement shadow = default;
            bool hasVal = false;
            bool hasShadow = false;

            foreach (JsonProperty prop in container.EnumerateObject())
            {
                if (skipUtf8 is not null && MatchesAnyUtf8Name(prop, skipUtf8))
                {
                    continue;
                }

                string propName = prop.Name;
                if (propName.Length > choiceGroupName.Length
                    && propName[0] == '_'
                    && index.ByShadowConcreteChoice.TryGetValue(propName, out ChoiceEntry shadowCe)
                    && string.Equals(shadowCe.ChoiceGroupName, choiceGroupName, StringComparison.Ordinal))
                {
                    if (matched is not null && !ReferenceEquals(matched, shadowCe))
                    {
                        hasVal = false;
                        val = default;
                    }

                    matched = shadowCe;
                    shadow = prop.Value;
                    hasShadow = true;
                }
                else if (index.ByConcreteChoice.TryGetValue(propName, out ChoiceEntry ce)
                    && string.Equals(ce.ChoiceGroupName, choiceGroupName, StringComparison.Ordinal))
                {
                    if (matched is not null && !ReferenceEquals(matched, ce))
                    {
                        hasShadow = false;
                        shadow = default;
                    }

                    matched = ce;
                    val = prop.Value;
                    hasVal = true;
                }
            }

            if (matched is null)
            {
                return Array.Empty<IElement>();
            }

            TypeChildIndex childIndex = matched.TargetChildIndex ??= matched.Target.Info.IsPrimitive ? null : GetTypeChildIndex(_schema, matched.Target);
            return MaterializeProperty(matched.ConcreteName, matched.Target, hasVal ? val : default, hasShadow ? shadow : default, childIndex);
        }

        private static bool MatchesAnyUtf8Name(JsonProperty prop, byte[][] namesUtf8)
        {
            for (int i = 0; i < namesUtf8.Length; i++)
            {
                if (prop.NameEquals(namesUtf8[i]))
                {
                    return true;
                }
            }

            return false;
        }

        private IReadOnlyList<IElement> GetAllChildren(JsonElement container, TypeChildIndex index)
        {
            List<IElement> list = null;
            bool emittedMeta = false;

            foreach (JsonProperty prop in container.EnumerateObject())
            {
                string propName = prop.Name;
                if (propName.Length == 0 || string.Equals(propName, "resourceType", StringComparison.Ordinal))
                {
                    continue;
                }

                if (_isRoot && string.Equals(propName, "meta", StringComparison.Ordinal) && (_lastUpdatedOverride != null || _versionIdOverride != null))
                {
                    emittedMeta = true;
                    IType metaType = index.ByName.TryGetValue("meta", out ChildMeta m) ? m.Target : _schema.GetTypeDefinition("Meta");
                    (list ??= new List<IElement>(8)).Add(new JsonElementElement(
                        prop.Value,
                        default,
                        _schema,
                        metaType,
                        "meta",
                        metaType?.Info.Name ?? "Meta",
                        Location,
                        -1,
                        _lastUpdatedOverride,
                        _versionIdOverride,
                        isMetaOverrideNode: true));
                    continue;
                }

                string effectiveName;
                JsonElement val;
                JsonElement shadow;
                if (propName[0] == '_')
                {
                    effectiveName = propName.Substring(1);
                    if (container.TryGetProperty(effectiveName, out _))
                    {
                        continue;
                    }

                    val = default;
                    shadow = prop.Value;
                }
                else
                {
                    effectiveName = propName;
                    val = prop.Value;
                    container.TryGetProperty("_" + propName, out shadow);
                }

                IType target = ResolveTargetType(index, effectiveName);
                if (target is null)
                {
                    continue;
                }

                AppendProperty(effectiveName, target, val, shadow, ref list);
            }

            if (_isRoot && !emittedMeta && (_lastUpdatedOverride != null || _versionIdOverride != null))
            {
                IType metaType = index.ByName.TryGetValue("meta", out ChildMeta m) ? m.Target : _schema.GetTypeDefinition("Meta");
                (list ??= new List<IElement>(4)).Add(new JsonElementElement(
                    default,
                    default,
                    _schema,
                    metaType,
                    "meta",
                    metaType?.Info.Name ?? "Meta",
                    Location,
                    -1,
                    _lastUpdatedOverride,
                    _versionIdOverride,
                    isMetaOverrideNode: true));
            }

            return list ?? (IReadOnlyList<IElement>)Array.Empty<IElement>();
        }

        private IReadOnlyList<IElement> GetMetaChildren(string name)
        {
            if (name != null)
            {
                if (string.Equals(name, "lastUpdated", StringComparison.Ordinal) && _lastUpdatedOverride != null)
                {
                    JsonElement shadow = default;
                    if (_element.ValueKind == JsonValueKind.Object)
                    {
                        _element.TryGetProperty("_lastUpdated", out shadow);
                    }

                    return new JsonElementElement(default, shadow, _schema, _schema.GetTypeDefinition("instant"), "lastUpdated", "instant", Location, -1, syntheticPrimitiveText: _lastUpdatedOverride);
                }

                if (string.Equals(name, "versionId", StringComparison.Ordinal) && _versionIdOverride != null)
                {
                    JsonElement shadow = default;
                    if (_element.ValueKind == JsonValueKind.Object)
                    {
                        _element.TryGetProperty("_versionId", out shadow);
                    }

                    return new JsonElementElement(default, shadow, _schema, _schema.GetTypeDefinition("id"), "versionId", "id", Location, -1, syntheticPrimitiveText: _versionIdOverride);
                }

                if (_element.ValueKind == JsonValueKind.Object && _type is not null)
                {
                    return GetNamedChildren(_element, GetTypeChildIndex(_schema, _type), name);
                }

                return Array.Empty<IElement>();
            }

            var list = new List<IElement>(4);
            bool emittedLu = false;
            bool emittedVer = false;
            TypeChildIndex index = _type is not null ? GetTypeChildIndex(_schema, _type) : null;

            if (_element.ValueKind == JsonValueKind.Object && index is not null)
            {
                foreach (JsonProperty prop in _element.EnumerateObject())
                {
                    if (string.Equals(prop.Name, "lastUpdated", StringComparison.Ordinal) && _lastUpdatedOverride != null)
                    {
                        emittedLu = true;
                        _element.TryGetProperty("_lastUpdated", out JsonElement luShadow);
                        list.Add(new JsonElementElement(default, luShadow, _schema, _schema.GetTypeDefinition("instant"), "lastUpdated", "instant", Location, -1, syntheticPrimitiveText: _lastUpdatedOverride));
                        continue;
                    }

                    if (string.Equals(prop.Name, "versionId", StringComparison.Ordinal) && _versionIdOverride != null)
                    {
                        emittedVer = true;
                        _element.TryGetProperty("_versionId", out JsonElement verShadow);
                        list.Add(new JsonElementElement(default, verShadow, _schema, _schema.GetTypeDefinition("id"), "versionId", "id", Location, -1, syntheticPrimitiveText: _versionIdOverride));
                        continue;
                    }

                    if (prop.Name.Length > 0 && prop.Name[0] == '_')
                    {
                        string bn = prop.Name.Substring(1);
                        if (_element.TryGetProperty(bn, out _))
                        {
                            continue;
                        }

                        if (string.Equals(bn, "lastUpdated", StringComparison.Ordinal) && _lastUpdatedOverride != null)
                        {
                            emittedLu = true;
                            list.Add(new JsonElementElement(default, prop.Value, _schema, _schema.GetTypeDefinition("instant"), "lastUpdated", "instant", Location, -1, syntheticPrimitiveText: _lastUpdatedOverride));
                            continue;
                        }

                        if (string.Equals(bn, "versionId", StringComparison.Ordinal) && _versionIdOverride != null)
                        {
                            emittedVer = true;
                            list.Add(new JsonElementElement(default, prop.Value, _schema, _schema.GetTypeDefinition("id"), "versionId", "id", Location, -1, syntheticPrimitiveText: _versionIdOverride));
                            continue;
                        }

                        IType t = ResolveTargetType(index, bn);
                        if (t is not null)
                        {
                            AppendProperty(bn, t, default, prop.Value, ref list);
                        }
                    }
                    else
                    {
                        _element.TryGetProperty("_" + prop.Name, out JsonElement sh);
                        IType t = ResolveTargetType(index, prop.Name);
                        if (t is not null)
                        {
                            AppendProperty(prop.Name, t, prop.Value, sh, ref list);
                        }
                    }
                }
            }

            if (!emittedVer && _versionIdOverride != null)
            {
                list.Add(new JsonElementElement(default, default, _schema, _schema.GetTypeDefinition("id"), "versionId", "id", Location, -1, syntheticPrimitiveText: _versionIdOverride));
            }

            if (!emittedLu && _lastUpdatedOverride != null)
            {
                list.Add(new JsonElementElement(default, default, _schema, _schema.GetTypeDefinition("instant"), "lastUpdated", "instant", Location, -1, syntheticPrimitiveText: _lastUpdatedOverride));
            }

            return list;
        }

        private IReadOnlyList<IElement> MaterializeProperty(string propName, IType target, JsonElement val, JsonElement shadow, TypeChildIndex targetChildIndex = null)
        {
            if (val.ValueKind == JsonValueKind.Array || shadow.ValueKind == JsonValueKind.Array)
            {
                int vLen = val.ValueKind == JsonValueKind.Array ? val.GetArrayLength() : 0;
                int sLen = shadow.ValueKind == JsonValueKind.Array ? shadow.GetArrayLength() : 0;
                int count = Math.Max(vLen, sLen);
                if (count == 0)
                {
                    return Array.Empty<IElement>();
                }

                if (count == 1)
                {
                    JsonElement v0 = vLen > 0 ? val[0] : default;
                    JsonElement s0 = sLen > 0 ? shadow[0] : default;
                    if (IsNullOrUndefined(v0) && IsNullOrUndefined(s0))
                    {
                        return Array.Empty<IElement>();
                    }

                    return CreateChild(propName, target, v0, s0, 0, targetChildIndex);
                }

                var list = new List<IElement>(count);
                JsonElement.ArrayEnumerator vEnum = vLen > 0 ? val.EnumerateArray() : default;
                JsonElement.ArrayEnumerator sEnum = sLen > 0 ? shadow.EnumerateArray() : default;
                for (int i = 0; i < count; i++)
                {
                    JsonElement vi = i < vLen && vEnum.MoveNext() ? vEnum.Current : default;
                    JsonElement si = i < sLen && sEnum.MoveNext() ? sEnum.Current : default;
                    if (IsNullOrUndefined(vi) && IsNullOrUndefined(si))
                    {
                        continue;
                    }

                    list.Add(CreateChild(propName, target, vi, si, i, targetChildIndex));
                }

                return list;
            }

            if (IsNullOrUndefined(val) && IsNullOrUndefined(shadow))
            {
                return Array.Empty<IElement>();
            }

            return CreateChild(propName, target, val, shadow, -1, targetChildIndex);
        }

        private void AppendProperty(string propName, IType target, JsonElement val, JsonElement shadow, ref List<IElement> list)
        {
            if (val.ValueKind == JsonValueKind.Array || shadow.ValueKind == JsonValueKind.Array)
            {
                int vLen = val.ValueKind == JsonValueKind.Array ? val.GetArrayLength() : 0;
                int sLen = shadow.ValueKind == JsonValueKind.Array ? shadow.GetArrayLength() : 0;
                int count = Math.Max(vLen, sLen);
                JsonElement.ArrayEnumerator vEnum = vLen > 0 ? val.EnumerateArray() : default;
                JsonElement.ArrayEnumerator sEnum = sLen > 0 ? shadow.EnumerateArray() : default;
                for (int i = 0; i < count; i++)
                {
                    JsonElement vi = i < vLen && vEnum.MoveNext() ? vEnum.Current : default;
                    JsonElement si = i < sLen && sEnum.MoveNext() ? sEnum.Current : default;
                    if (IsNullOrUndefined(vi) && IsNullOrUndefined(si))
                    {
                        continue;
                    }

                    (list ??= new List<IElement>(count)).Add(CreateChild(propName, target, vi, si, i));
                }

                return;
            }

            if (IsNullOrUndefined(val) && IsNullOrUndefined(shadow))
            {
                return;
            }

            (list ??= new List<IElement>(4)).Add(CreateChild(propName, target, val, shadow, -1));
        }

        private JsonElementElement CreateChild(string propName, IType target, JsonElement val, JsonElement shadow, int arrayIndex, TypeChildIndex targetChildIndex = null)
        {
            IType effectiveType = target;
            string instanceType = target.Info.Name;
            if (val.ValueKind == JsonValueKind.Object &&
                val.TryGetProperty("resourceType", out JsonElement rt) &&
                rt.ValueKind == JsonValueKind.String)
            {
                string rtName = IgnixaResourceJsonWriter.GetStringAllowingLoneSurrogates(rt);
                if (!string.IsNullOrEmpty(rtName))
                {
                    IType rtType = _schema.GetTypeDefinition(rtName);
                    if (rtType is not null)
                    {
                        effectiveType = rtType;
                        instanceType = rtName;
                        targetChildIndex = null;
                    }
                }
            }

            return new JsonElementElement(val, shadow, _schema, effectiveType, propName, instanceType, Location, arrayIndex, childIndex: targetChildIndex);
        }

        private object ComputeValue()
        {
            if (_syntheticPrimitiveText != null)
            {
                return _syntheticPrimitiveText;
            }

            switch (_element.ValueKind)
            {
                case JsonValueKind.String:
                    string s = IgnixaResourceJsonWriter.GetStringAllowingLoneSurrogates(_element);
                    if (_instanceType == "boolean")
                    {
                        if (string.Equals(s, "true", StringComparison.Ordinal))
                        {
                            return BoxedTrue;
                        }

                        if (string.Equals(s, "false", StringComparison.Ordinal))
                        {
                            return BoxedFalse;
                        }

                        return s;
                    }

                    if (_instanceType is "integer" or "positiveInt" or "unsignedInt" && int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int si))
                    {
                        return si;
                    }

                    if (_instanceType == "integer64" && long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out long sl))
                    {
                        return sl;
                    }

                    if (_instanceType == "decimal" && decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out decimal sd))
                    {
                        return sd;
                    }

                    return s;

                case JsonValueKind.True:
                    return BoxedTrue;

                case JsonValueKind.False:
                    return BoxedFalse;

                case JsonValueKind.Number:
                    if (_instanceType is "integer" or "positiveInt" or "unsignedInt")
                    {
                        return _element.TryGetInt32(out int iv) ? iv : _element.GetRawText();
                    }

                    if (_instanceType == "integer64")
                    {
                        return _element.TryGetInt64(out long lv) ? lv : _element.GetRawText();
                    }

                    if (_instanceType == "decimal")
                    {
                        return _element.TryGetDecimal(out decimal dv) ? dv : _element.GetRawText();
                    }

                    return _element.TryGetDecimal(out decimal fallbackDec) ? fallbackDec : _element.GetRawText();

                default:
                    return null;
            }
        }

        private static bool IsNullOrUndefined(JsonElement el) => el.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null;

        private static IType ResolveTargetType(TypeChildIndex index, string name)
        {
            if (index.ByName.TryGetValue(name, out ChildMeta cm) && cm.Target is not null)
            {
                return cm.Target;
            }

            if (index.ByConcreteChoice.TryGetValue(name, out ChoiceEntry ce))
            {
                return ce.Target;
            }

            return null;
        }

        private static TypeChildIndex GetTypeChildIndex(IFhirSchemaProvider schema, IType parent)
        {
            ConcurrentDictionary<string, TypeChildIndex> bySchema = SchemaCache.GetOrCreateValue(schema);
            return bySchema.GetOrAdd(parent.Info.Name, static (_, args) => BuildTypeChildIndex(args.schema, args.parent), (schema, parent));
        }

        private static TypeChildIndex BuildTypeChildIndex(IFhirSchemaProvider schema, IType parent)
        {
            var byName = new Dictionary<string, ChildMeta>(StringComparer.Ordinal);
            var byChoice = new Dictionary<string, ChoiceEntry>(StringComparer.Ordinal);
            var byShadowChoice = new Dictionary<string, ChoiceEntry>(StringComparer.Ordinal);
            var nonChoiceNames = new List<string>(8);
            bool hasLargeChoice = false;

            foreach (IType child in parent.Children)
            {
                if (child is not ITypeExtended metadata)
                {
                    continue;
                }

                string childName = child.Info.Name;
                if (child.Info.IsChoiceElement)
                {
                    var choices = new List<ChoiceEntry>(metadata.Types.Count);
                    foreach (ITypeReference candidate in metadata.Types)
                    {
                        string code = candidate.Code;
                        if (string.IsNullOrEmpty(code))
                        {
                            continue;
                        }

                        IType target = schema.GetTypeDefinition(code);
                        if (target is null)
                        {
                            continue;
                        }

                        string concreteName = string.Concat(childName, char.ToUpperInvariant(code[0]).ToString(), code.AsSpan(1));
                        string shadow = target.Info.IsPrimitive ? "_" + concreteName : null;
                        var ce = new ChoiceEntry(childName, concreteName, target, shadow);
                        choices.Add(ce);
                        byChoice.TryAdd(concreteName, ce);
                        if (shadow != null)
                        {
                            byShadowChoice.TryAdd(shadow, ce);
                        }
                    }

                    if (choices.Count > 12)
                    {
                        hasLargeChoice = true;
                    }

                    byName[childName] = new ChildMeta(null, null, choices.ToArray());
                }
                else
                {
                    IType target = ResolveNonChoiceTarget(schema, parent, childName, metadata);
                    if (target is not null)
                    {
                        string shadow = target.Info.IsPrimitive || target.Info.Name == "xhtml" ? "_" + childName : null;
                        byName[childName] = new ChildMeta(target, shadow, null);
                        nonChoiceNames.Add(childName);
                        if (shadow != null)
                        {
                            nonChoiceNames.Add(shadow);
                        }
                    }
                }
            }

            byte[][] nonChoiceNamesUtf8 = null;
            if (hasLargeChoice && nonChoiceNames.Count is > 0 and <= 8)
            {
                nonChoiceNamesUtf8 = new byte[nonChoiceNames.Count][];
                for (int i = 0; i < nonChoiceNames.Count; i++)
                {
                    nonChoiceNamesUtf8[i] = Encoding.UTF8.GetBytes(nonChoiceNames[i]);
                }
            }

            return new TypeChildIndex(
                byName.ToFrozenDictionary(StringComparer.Ordinal),
                byChoice.ToFrozenDictionary(StringComparer.Ordinal),
                byShadowChoice.ToFrozenDictionary(StringComparer.Ordinal),
                nonChoiceNamesUtf8);
        }

        private static IType ResolveNonChoiceTarget(IFhirSchemaProvider schema, IType parent, string childName, ITypeExtended metadata)
        {
            if (metadata.ContentReference is { Length: > 0 } reference)
            {
                return schema.GetTypeDefinition(reference.TrimStart('#'));
            }

            string code = metadata.DefaultTypeName;
            if (code is "BackboneElement" or "BackboneType" or "Element"
                && schema.GetTypeDefinition($"{parent.Info.Name}.{childName}") is IType backbone)
            {
                return backbone;
            }

            return code is null ? null : schema.GetTypeDefinition(code);
        }

        private sealed record TypeChildIndex(
            FrozenDictionary<string, ChildMeta> ByName,
            FrozenDictionary<string, ChoiceEntry> ByConcreteChoice,
            FrozenDictionary<string, ChoiceEntry> ByShadowConcreteChoice,
            byte[][] NonChoicePropertyNamesUtf8);

        private sealed class ChildMeta
        {
            public ChildMeta(IType target, string shadowName, ChoiceEntry[] choices)
            {
                Target = target;
                ShadowName = shadowName;
                Choices = choices;
            }

            public IType Target { get; }

            public string ShadowName { get; }

            public ChoiceEntry[] Choices { get; }

            public TypeChildIndex TargetChildIndex { get; set; }
        }

        private sealed class ChoiceEntry
        {
            public ChoiceEntry(string choiceGroupName, string concreteName, IType target, string shadowName)
            {
                ChoiceGroupName = choiceGroupName;
                ConcreteName = concreteName;
                ConcreteNameUtf8 = Encoding.UTF8.GetBytes(concreteName);
                Target = target;
                ShadowNameUtf8 = shadowName != null ? Encoding.UTF8.GetBytes(shadowName) : null;
            }

            public string ChoiceGroupName { get; }

            public string ConcreteName { get; }

            public byte[] ConcreteNameUtf8 { get; }

            public IType Target { get; }

            public byte[] ShadowNameUtf8 { get; }

            public TypeChildIndex TargetChildIndex { get; set; }
        }
    }
}
