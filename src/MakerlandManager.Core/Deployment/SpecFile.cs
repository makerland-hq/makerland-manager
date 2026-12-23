using YamlDotNet.Core;
using YamlDotNet.Core.Events;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace MakerlandManager.Core.Deployment;

/// <summary>A <see cref="VmSpec"/> as YAML, the file the app saves and <c>mm vm create --spec</c> reads. Holds no secrets.</summary>
public static class SpecFile
{
    private static readonly ISerializer Serializer = new SerializerBuilder()
        .WithNamingConvention(HyphenatedNamingConvention.Instance)
        .ConfigureDefaultValuesHandling(DefaultValuesHandling.OmitNull | DefaultValuesHandling.OmitEmptyCollections)
        .WithNewLine("\n")
        .Build();

    private static readonly IDeserializer Deserializer = new DeserializerBuilder()
        .WithNamingConvention(HyphenatedNamingConvention.Instance)
        .WithNodeDeserializer(new TargetNames(), at => at.OnTop())
        .Build();

    public static string Write(VmSpec spec) => Serializer.Serialize(spec);

    /// <exception cref="YamlException">The YAML isn't a spec, such as a key that isn't a setting.</exception>
    public static VmSpec Read(string yaml)
    {
        try
        {
            return Deserializer.Deserialize<VmSpec?>(yaml) ?? new VmSpec();
        }
        catch (YamlException e) when (e.InnerException is YamlException { InnerException: null } inner)
        {
            throw new YamlException(e.Start, e.End, inner.Message);
        }
    }

    /// <summary>Says what a target looks like when a spec gives a name alone.</summary>
    private sealed class TargetNames : INodeDeserializer
    {
        public bool Deserialize(IParser reader, Type expectedType, Func<IParser, Type, object?> nestedObjectDeserializer, out object? value, ObjectDeserializer rootDeserializer)
        {
            value = null;
            if (expectedType == typeof(VmTarget) && reader.Accept<Scalar>(out var name) && name.Value.Length > 0)
            {
                throw new YamlException(name.Start, name.End, $"target must say which kind it is: \"cluster: {name.Value}\" or \"host: {name.Value}\" on a line of its own under target.");
            }

            return false;
        }
    }
}
