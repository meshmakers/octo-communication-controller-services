using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts.DependencyGraph;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;

namespace Meshmakers.Octo.Backend.CommunicationControllerServices.Services.WorkloadConfig;

/// <summary>
///     <see cref="IConfigEntityAttributes" /> over a runtime entity and the CK definition of its type. The CK
///     definition, not the stored value, decides what an attribute is: a SECRET attribute counts as secret even while
///     it is unset, and an attribute the CK hides from readers outside methods counts as secret as well.
/// </summary>
public sealed class CkConfigEntityAttributes : IConfigEntityAttributes
{
    // A record nested deeper than this is treated as holding a secret: the walk below stops instead of recursing
    // without bound on a malformed or self-referencing definition.
    private const int MaxRecordDepth = 8;

    private readonly RtTypeWithAttributes _entity;
    private readonly CkTypeWithAttributesGraph _type;
    private readonly Func<CkId<CkRecordId>, CkRecordGraph?> _resolveRecord;

    /// <summary>Creates the view.</summary>
    /// <param name="entity">The config entity.</param>
    /// <param name="type">The CK definition of the entity's type.</param>
    /// <param name="resolveRecord">Returns the CK definition of a record type, or null when unknown.</param>
    public CkConfigEntityAttributes(RtTypeWithAttributes entity, CkTypeWithAttributesGraph type,
        Func<CkId<CkRecordId>, CkRecordGraph?> resolveRecord)
    {
        _entity = entity ?? throw new ArgumentNullException(nameof(entity));
        _type = type ?? throw new ArgumentNullException(nameof(type));
        _resolveRecord = resolveRecord ?? throw new ArgumentNullException(nameof(resolveRecord));
    }

    /// <summary>Creates the view from the tenant's CK cache.</summary>
    public static CkConfigEntityAttributes FromCache(RtTypeWithAttributes entity, CkTypeWithAttributesGraph type,
        ICkCacheService ckCache, string tenantId)
    {
        return new CkConfigEntityAttributes(entity, type,
            id => ckCache.TryGetCkRecord(tenantId, id, out var record) ? record : null);
    }

    /// <inheritdoc />
    public ConfigAttributeLookup Lookup(IReadOnlyList<string> path)
    {
        if (path.Count is 0 or > 2)
        {
            return new ConfigAttributeLookup(ConfigAttributeKind.Unknown, null, string.Join('.', path));
        }

        var attribute = Find(_type, path[0]);
        if (attribute is null)
        {
            return new ConfigAttributeLookup(ConfigAttributeKind.Unknown, null, path[0]);
        }

        var name = attribute.AttributeName;
        var value = _entity.GetAttributeValueOrDefault(name);
        if (path.Count == 1)
        {
            return Result(Classify(attribute, 0), value, name);
        }

        // Attr.Member: only a single record may be stepped into. The record itself must not be hidden.
        if (!attribute.IsReadableOutsideMethod)
        {
            return new ConfigAttributeLookup(ConfigAttributeKind.Hidden, null, name);
        }

        if (attribute.ValueType != AttributeValueTypesDto.Record || attribute.ValueCkRecordId is null)
        {
            return new ConfigAttributeLookup(ConfigAttributeKind.Unknown, null, $"{name}.{path[1]}");
        }

        var record = _resolveRecord(attribute.ValueCkRecordId);
        var member = record is null ? null : Find(record, path[1]);
        if (member is null)
        {
            return new ConfigAttributeLookup(ConfigAttributeKind.Unknown, null, $"{name}.{path[1]}");
        }

        var memberName = $"{name}.{member.AttributeName}";
        var memberValue = value is RtTypeWithAttributes rtRecord
            ? rtRecord.GetAttributeValueOrDefault(member.AttributeName)
            : value is IReadOnlyDictionary<string, object?> dictionary &&
              dictionary.TryGetValue(member.AttributeName, out var stored)
                ? stored
                : null;
        return Result(Classify(member, 1), memberValue, memberName);
    }

    // A hidden attribute's value never leaves this class.
    private static ConfigAttributeLookup Result(ConfigAttributeKind kind, object? value, string name) =>
        new(kind, kind == ConfigAttributeKind.Hidden ? null : value, name);

    private ConfigAttributeKind Classify(CkTypeAttributeGraph attribute, int depth)
    {
        if (!attribute.IsReadableOutsideMethod)
        {
            return ConfigAttributeKind.Hidden;
        }

        if (attribute.ValueType == AttributeValueTypesDto.Secret)
        {
            return ConfigAttributeKind.Secret;
        }

        return attribute.ValueType switch
        {
            AttributeValueTypesDto.Record or AttributeValueTypesDto.RecordArray =>
                RecordHoldsSecret(attribute.ValueCkRecordId, depth + 1)
                    ? ConfigAttributeKind.CompositeWithSecret
                    : ConfigAttributeKind.Composite,
            AttributeValueTypesDto.String or AttributeValueTypesDto.Int or AttributeValueTypesDto.Int64
                or AttributeValueTypesDto.Double or AttributeValueTypesDto.Boolean or AttributeValueTypesDto.DateTime
                or AttributeValueTypesDto.DateTimeOffset or AttributeValueTypesDto.Enum => ConfigAttributeKind.Scalar,
            _ => ConfigAttributeKind.Composite,
        };
    }

    private bool RecordHoldsSecret(CkId<CkRecordId>? recordId, int depth)
    {
        if (recordId is null || depth > MaxRecordDepth)
        {
            return true;
        }

        var record = _resolveRecord(recordId);
        if (record is null)
        {
            // Unknown definition: fail closed.
            return true;
        }

        foreach (var member in record.AllAttributes.Values)
        {
            if (IsSecret(member))
            {
                return true;
            }

            if (member.ValueType is AttributeValueTypesDto.Record or AttributeValueTypesDto.RecordArray &&
                RecordHoldsSecret(member.ValueCkRecordId, depth + 1))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>SECRET value type, or an attribute the CK does not expose to readers outside methods.</summary>
    internal static bool IsSecret(CkTypeAttributeGraph attribute)
    {
        return attribute.ValueType == AttributeValueTypesDto.Secret || !attribute.IsReadableOutsideMethod;
    }

    private static CkTypeAttributeGraph? Find(CkTypeWithAttributesGraph type, string name)
    {
        if (type.AllAttributesByName.TryGetValue(name, out var exact))
        {
            return exact;
        }

        // Template authors write the GraphQL (camelCase) spelling as often as the CK one.
        return type.AllAttributesByName
            .Where(kv => string.Equals(kv.Key, name, StringComparison.OrdinalIgnoreCase))
            .Select(kv => kv.Value)
            .FirstOrDefault();
    }
}
