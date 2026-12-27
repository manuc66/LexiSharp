using System.Collections;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.VectorData;

namespace LexiSharp.VectorData;

internal sealed class VectorPropertyMapping<TRecord>
    where TRecord : class
{
    public VectorPropertyMapping(
        string name,
        int dimensions,
        string distanceFunction,
        Func<TRecord, ReadOnlyMemory<float>> getVector,
        Action<TRecord> clearVector,
        Action<TRecord, ReadOnlyMemory<float>> setVector)
    {
        Name = name;
        Dimensions = dimensions;
        DistanceFunction = distanceFunction;
        GetVector = getVector;
        ClearVector = clearVector;
        SetVector = setVector;
    }

    public string Name { get; }

    public int Dimensions { get; }

    public string DistanceFunction { get; }

    public Func<TRecord, ReadOnlyMemory<float>> GetVector { get; }

    public Action<TRecord> ClearVector { get; }

    public Action<TRecord, ReadOnlyMemory<float>> SetVector { get; }
}

internal abstract class RecordSchema<TRecord>
    where TRecord : class
{
    private static readonly MethodInfo MemberwiseCloneMethod =
        typeof(object).GetMethod("MemberwiseClone", BindingFlags.Instance | BindingFlags.NonPublic)!;

    public abstract IReadOnlyList<VectorPropertyMapping<TRecord>> Vectors { get; }

    public abstract IReadOnlyList<string> FullTextPropertyNames { get; }

    public abstract string GetId(TRecord record);

    public abstract string GetText(TRecord record);

    public abstract IReadOnlyDictionary<string, string> GetTextFields(TRecord record);

    public abstract IReadOnlyDictionary<string, string> GetFields(TRecord record);

    public abstract TRecord Clone(TRecord record, bool includeVectors);

    public abstract bool IsFullTextProperty(string propertyName);

    public static RecordSchema<TRecord> Create(VectorStoreCollectionDefinition? definition)
    {
        if (typeof(TRecord) == typeof(Dictionary<string, object?>)
            || typeof(Dictionary<string, object?>).IsAssignableFrom(typeof(TRecord)))
        {
            return (RecordSchema<TRecord>)(object)new DictionarySchema(definition);
        }

        return new PocoSchema(definition);
    }

    internal static string FormatFieldValue(object? value)
    {
        switch (value)
        {
            case null:
                return null!;
            case string text:
                return text;
            case bool flag:
                return flag ? "true" : "false";
            case IEnumerable sequence:
            {
                var parts = new List<string>();

                foreach (object? item in sequence)
                {
                    if (item is not null)
                        parts.Add(FormatScalar(item));
                }

                return string.Join('|', parts);
            }
            default:
                return FormatScalar(value);
        }
    }

    private static string FormatScalar(object value) => value switch
    {
        string text => text,
        bool flag => flag ? "true" : "false",
        IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? string.Empty,
    };

    internal static bool TryReadVector(object? value, out ReadOnlyMemory<float> vector)
    {
        switch (value)
        {
            case null:
                vector = default;
                return false;

            case ReadOnlyMemory<float> memory:
                vector = memory;
                return true;

            case Memory<float> memory:
                vector = memory;
                return true;

            case float[] array:
                vector = array;
                return true;

            case Embedding<float> embedding:
                vector = embedding.Vector;
                return true;

            case IEnumerable<float> sequence:
                vector = sequence.ToArray();
                return true;

            default:
                vector = default;
                return false;
        }
    }

    internal static bool IsVectorType(Type type) =>
        type == typeof(ReadOnlyMemory<float>)
        || type == typeof(Memory<float>)
        || type == typeof(float[])
        || type == typeof(Embedding<float>)
        || type == typeof(IReadOnlyList<float>)
        || type == typeof(IEnumerable<float>);

    internal static string KeyToString(object? key)
    {
        if (key is null)
            throw new ArgumentException("A record key cannot be null.");

        string text = key switch
        {
            string value => value,
            IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
            _ => key.ToString() ?? string.Empty,
        };

        if (text.Length == 0)
            throw new ArgumentException("A record key cannot be empty.");

        return text;
    }

    internal static TRecord CloneWith(TRecord record, bool includeVectors, IReadOnlyList<VectorPropertyMapping<TRecord>> vectors)
    {
        var clone = (TRecord)MemberwiseCloneMethod.Invoke(record, null)!;

        if (!includeVectors)
        {
            foreach (VectorPropertyMapping<TRecord> vector in vectors)
                vector.ClearVector(clone);
        }

        return clone;
    }

    private sealed class PocoSchema : RecordSchema<TRecord>
    {
        private readonly PropertyInfo _keyProperty;
        private readonly PropertyInfo[] _dataProperties;
        private readonly PropertyInfo[] _fullTextProperties;
        private readonly List<VectorPropertyMapping<TRecord>> _vectors;
        private readonly HashSet<string> _fullTextNames;

        public PocoSchema(VectorStoreCollectionDefinition? definition)
        {
            Type type = typeof(TRecord);
            PropertyInfo[] properties = type
                .GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Where(property => property.GetMethod is not null && property.GetIndexParameters().Length == 0)
                .ToArray();

            List<VectorStoreProperty> definitionProperties = definition?.Properties?.ToList()
                ?? new List<VectorStoreProperty>();

            VectorStoreKeyProperty? definitionKey = definitionProperties.OfType<VectorStoreKeyProperty>().FirstOrDefault();
            _keyProperty = properties.FirstOrDefault(property => property.GetCustomAttribute<VectorStoreKeyAttribute>() is not null)
                ?? (definitionKey is null
                    ? null
                    : properties.FirstOrDefault(property => string.Equals(property.Name, definitionKey.Name, StringComparison.OrdinalIgnoreCase)))
                ?? throw new InvalidOperationException(
                    $"Record type '{type.Name}' has no key property. Add [VectorStoreKey] or provide a VectorStoreCollectionDefinition.");

            List<VectorStoreVectorProperty> definitionVectors = definitionProperties
                .OfType<VectorStoreVectorProperty>()
                .ToList();

            _vectors = new List<VectorPropertyMapping<TRecord>>();

            foreach (PropertyInfo property in properties)
            {
                VectorStoreVectorAttribute? attribute = property.GetCustomAttribute<VectorStoreVectorAttribute>();
                VectorStoreVectorProperty? definitionVector = definitionVectors.FirstOrDefault(
                    candidate => string.Equals(candidate.Name, property.Name, StringComparison.OrdinalIgnoreCase));

                if (attribute is null && definitionVector is null)
                    continue;

                int dimensions = attribute?.Dimensions ?? definitionVector?.Dimensions ?? 0;
                string distanceFunction = attribute?.DistanceFunction
                    ?? definitionVector?.DistanceFunction
                    ?? DistanceFunction.CosineSimilarity;
                PropertyInfo captured = property;

                _vectors.Add(new VectorPropertyMapping<TRecord>(
                    property.Name,
                    dimensions,
                    distanceFunction,
                    record => ReadPropertyVector(captured, record),
                    record => ClearVectorProperty(captured, record),
                    (record, vector) => SetVectorProperty(captured, record, vector)));
            }

            if (_vectors.Count == 0)
            {
                foreach (PropertyInfo property in properties)
                {
                    if (!IsVectorType(property.PropertyType))
                        continue;

                    PropertyInfo captured = property;
                    _vectors.Add(new VectorPropertyMapping<TRecord>(
                        property.Name,
                        DimensionsOf(property.PropertyType),
                        DistanceFunction.CosineSimilarity,
                        record => ReadPropertyVector(captured, record),
                        record => ClearVectorProperty(captured, record),
                        (record, vector) => SetVectorProperty(captured, record, vector)));
                }
            }

            if (_vectors.Count == 0)
            {
                throw new InvalidOperationException(
                    $"Record type '{type.Name}' has no vector property. Add [VectorStoreVector] or provide a VectorStoreCollectionDefinition.");
            }

            HashSet<string> vectorNames = _vectors.Select(vector => vector.Name).ToHashSet(StringComparer.Ordinal);
            _dataProperties = properties
                .Where(property => !ReferenceEquals(property, _keyProperty) && !vectorNames.Contains(property.Name))
                .ToArray();

            _fullTextNames = new HashSet<string>(StringComparer.Ordinal);

            foreach (PropertyInfo property in _dataProperties)
            {
                VectorStoreDataAttribute? attribute = property.GetCustomAttribute<VectorStoreDataAttribute>();
                VectorStoreDataProperty? definitionData = definitionProperties
                    .OfType<VectorStoreDataProperty>()
                    .FirstOrDefault(candidate => string.Equals(candidate.Name, property.Name, StringComparison.OrdinalIgnoreCase));

                if ((attribute?.IsFullTextIndexed ?? false) || (definitionData?.IsFullTextIndexed ?? false))
                    _fullTextNames.Add(property.Name);
            }

            if (_fullTextNames.Count == 0)
            {
                foreach (PropertyInfo property in _dataProperties)
                {
                    if (property.PropertyType == typeof(string))
                        _fullTextNames.Add(property.Name);
                }
            }

            _fullTextProperties = _dataProperties
                .Where(property => _fullTextNames.Contains(property.Name))
                .ToArray();
        }

        public override IReadOnlyList<VectorPropertyMapping<TRecord>> Vectors => _vectors;

        public override IReadOnlyList<string> FullTextPropertyNames =>
            _fullTextProperties.Select(property => property.Name).ToArray();

        public override string GetId(TRecord record)
        {
            ArgumentNullException.ThrowIfNull(record);
            return KeyToString(_keyProperty.GetValue(record));
        }

        public override string GetText(TRecord record)
        {
            ArgumentNullException.ThrowIfNull(record);
            var parts = new List<string>();

            foreach (PropertyInfo property in _fullTextProperties)
            {
                object? value = property.GetValue(record);

                if (value is not null)
                    parts.Add(FormatFieldValue(value));
            }

            return string.Join(' ', parts);
        }

        public override IReadOnlyDictionary<string, string> GetTextFields(TRecord record)
        {
            ArgumentNullException.ThrowIfNull(record);
            var fields = new Dictionary<string, string>(_fullTextProperties.Length, StringComparer.Ordinal);

            foreach (PropertyInfo property in _fullTextProperties)
            {
                object? value = property.GetValue(record);
                fields[property.Name] = value is null ? string.Empty : FormatFieldValue(value);
            }

            return fields;
        }

        public override IReadOnlyDictionary<string, string> GetFields(TRecord record)
        {
            ArgumentNullException.ThrowIfNull(record);
            var fields = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [_keyProperty.Name] = GetId(record),
            };

            foreach (PropertyInfo property in _dataProperties)
            {
                object? value = property.GetValue(record);

                if (value is null)
                    continue;

                fields[property.Name] = FormatFieldValue(value);
            }

            return fields;
        }

        public override TRecord Clone(TRecord record, bool includeVectors) =>
            CloneWith(record, includeVectors, _vectors);

        public override bool IsFullTextProperty(string propertyName) =>
            _fullTextNames.Contains(propertyName);

        private static ReadOnlyMemory<float> ReadPropertyVector(PropertyInfo property, TRecord record)
        {
            object? value = property.GetValue(record);
            return TryReadVector(value, out ReadOnlyMemory<float> vector) ? vector : default;
        }

        private static void ClearVectorProperty(PropertyInfo property, TRecord record)
        {
            FieldInfo? backing = property.DeclaringType?.GetField(
                $"<{property.Name}>k__BackingField",
                BindingFlags.Instance | BindingFlags.NonPublic);

            if (backing is not null)
            {
                backing.SetValue(record, default);
                return;
            }

            if (property.SetMethod is not null)
                property.SetValue(record, property.PropertyType.IsValueType ? Activator.CreateInstance(property.PropertyType) : null);
        }

        private static void SetVectorProperty(PropertyInfo property, TRecord record, ReadOnlyMemory<float> vector)
        {
            Type propertyType = Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType;
            object? value = propertyType switch
            {
                Type type when type == typeof(ReadOnlyMemory<float>) => vector,
                Type type when type == typeof(Memory<float>) => new Memory<float>(vector.ToArray()),
                Type type when type == typeof(float[]) => vector.ToArray(),
                Type type when type == typeof(Embedding<float>) => new Embedding<float>(vector),
                Type type when type == typeof(IReadOnlyList<float>) => vector.ToArray(),
                Type type when type == typeof(IEnumerable<float>) => vector.ToArray(),
                _ => null,
            };

            if (value is null)
                return;

            FieldInfo? backing = property.DeclaringType?.GetField(
                $"<{property.Name}>k__BackingField",
                BindingFlags.Instance | BindingFlags.NonPublic);

            if (backing is not null)
            {
                backing.SetValue(record, value);
                return;
            }

            property.SetMethod?.Invoke(record, [value]);
        }

        private static int DimensionsOf(Type type) => 0;
    }

    private sealed class DictionarySchema : RecordSchema<Dictionary<string, object?>>
    {
        private readonly string _keyName;
        private readonly List<VectorPropertyMapping<Dictionary<string, object?>>> _vectors;
        private readonly HashSet<string> _vectorNames;
        private readonly HashSet<string> _fullTextNames;
        private readonly List<string> _dataNames;

        public DictionarySchema(VectorStoreCollectionDefinition? definition)
        {
            if (definition is null)
            {
                throw new InvalidOperationException(
                    "Dynamic collections require a VectorStoreCollectionDefinition with key, vector and data properties.");
            }

            List<VectorStoreProperty> properties = definition.Properties?.ToList() ?? new List<VectorStoreProperty>();
            VectorStoreKeyProperty key = properties.OfType<VectorStoreKeyProperty>().FirstOrDefault()
                ?? throw new InvalidOperationException("A dynamic collection definition requires a VectorStoreKeyProperty.");

            _keyName = key.Name;
            _vectors = new List<VectorPropertyMapping<Dictionary<string, object?>>>();

            foreach (VectorStoreVectorProperty vector in properties.OfType<VectorStoreVectorProperty>())
            {
                string name = vector.Name;
                _vectors.Add(new VectorPropertyMapping<Dictionary<string, object?>>(
                    name,
                    vector.Dimensions,
                    vector.DistanceFunction ?? DistanceFunction.CosineSimilarity,
                    record => TryGetVector(record, name),
                    record => record.Remove(name),
                    (record, vector) => record[name] = vector));
            }

            if (_vectors.Count == 0)
                throw new InvalidOperationException("A dynamic collection definition requires at least one VectorStoreVectorProperty.");

            _vectorNames = _vectors.Select(vector => vector.Name).ToHashSet(StringComparer.Ordinal);
            _fullTextNames = new HashSet<string>(StringComparer.Ordinal);

            foreach (VectorStoreDataProperty data in properties.OfType<VectorStoreDataProperty>())
            {
                if (data.IsFullTextIndexed)
                    _fullTextNames.Add(data.Name);
            }

            _dataNames = properties
                .OfType<VectorStoreDataProperty>()
                .Select(data => data.Name)
                .ToList();
        }

        public override IReadOnlyList<VectorPropertyMapping<Dictionary<string, object?>>> Vectors => _vectors;

        public override IReadOnlyList<string> FullTextPropertyNames
        {
            get
            {
                if (_fullTextNames.Count == 0)
                    return _dataNames;

                return _dataNames.Where(_fullTextNames.Contains).ToArray();
            }
        }

        public override string GetId(Dictionary<string, object?> record)
        {
            ArgumentNullException.ThrowIfNull(record);

            if (!record.TryGetValue(_keyName, out object? value))
                throw new ArgumentException($"The dynamic record has no key '{_keyName}'.");

            return KeyToString(value);
        }

        public override string GetText(Dictionary<string, object?> record)
        {
            ArgumentNullException.ThrowIfNull(record);
            IEnumerable<string> names = _fullTextNames.Count > 0 ? _fullTextNames : DataKeys(record);
            var parts = new List<string>();

            foreach (string name in names)
            {
                if (record.TryGetValue(name, out object? value) && value is not null)
                    parts.Add(FormatFieldValue(value));
            }

            return string.Join(' ', parts);
        }

        public override IReadOnlyDictionary<string, string> GetTextFields(Dictionary<string, object?> record)
        {
            ArgumentNullException.ThrowIfNull(record);
            IEnumerable<string> names = _fullTextNames.Count > 0 ? _fullTextNames : DataKeys(record);
            var fields = new Dictionary<string, string>(StringComparer.Ordinal);

            foreach (string name in names)
            {
                if (record.TryGetValue(name, out object? value))
                    fields[name] = value is null ? string.Empty : FormatFieldValue(value);
            }

            return fields;
        }

        public override IReadOnlyDictionary<string, string> GetFields(Dictionary<string, object?> record)
        {
            ArgumentNullException.ThrowIfNull(record);
            var fields = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [_keyName] = GetId(record),
            };

            foreach (string name in DataKeys(record))
            {
                if (record.TryGetValue(name, out object? value) && value is not null)
                    fields[name] = FormatFieldValue(value);
            }

            return fields;
        }

        public override Dictionary<string, object?> Clone(Dictionary<string, object?> record, bool includeVectors)
        {
            ArgumentNullException.ThrowIfNull(record);
            var clone = new Dictionary<string, object?>(record, StringComparer.Ordinal);

            if (!includeVectors)
            {
                foreach (string name in _vectorNames)
                    clone.Remove(name);
            }

            return clone;
        }

        public override bool IsFullTextProperty(string propertyName)
        {
            if (string.Equals(propertyName, _keyName, StringComparison.OrdinalIgnoreCase)
                || _vectorNames.Contains(propertyName))
            {
                return false;
            }

            if (_fullTextNames.Count > 0)
                return _fullTextNames.Contains(propertyName);

            return _dataNames.Count == 0 || _dataNames.Contains(propertyName, StringComparer.OrdinalIgnoreCase);
        }

        private IEnumerable<string> DataKeys(Dictionary<string, object?> record)
        {
            if (_dataNames.Count > 0)
                return _dataNames;

            return record.Keys.Where(key => !string.Equals(key, _keyName, StringComparison.Ordinal) && !_vectorNames.Contains(key));
        }

        private static ReadOnlyMemory<float> TryGetVector(Dictionary<string, object?> record, string name) =>
            record.TryGetValue(name, out object? value) && TryReadVector(value, out ReadOnlyMemory<float> vector)
                ? vector
                : default;
    }
}
