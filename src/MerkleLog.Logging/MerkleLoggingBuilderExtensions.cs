using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Configuration;

namespace MerkleLog.Logging;

/// <summary>Registration of the Merkle log provider.</summary>
public static class MerkleLoggingBuilderExtensions
{
    /// <summary>
    /// Ships the app's logs to the Merkle Log Service. Does nothing at run time while <c>Url</c> is empty.
    /// </summary>
    /// <param name="builder">The logging builder.</param>
    /// <param name="section">The <c>MerkleLog</c> configuration section (see <see cref="MerkleLogOptions"/>).</param>
    /// <param name="configure">Optional extra settings, applied after the configuration.</param>
    public static ILoggingBuilder AddMerkleLog(this ILoggingBuilder builder, IConfiguration section, Action<MerkleLogOptions>? configure = null)
    {
        builder.AddConfiguration();
        var options = builder.Services.AddOptions<MerkleLogOptions>().Bind(section);
        if (configure is not null) options.Configure(configure);

        builder.Services.TryAddSingleton<MerkleLoggerProvider>();
        builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<ILoggerProvider, MerkleLoggerProvider>(sp => sp.GetRequiredService<MerkleLoggerProvider>()));
        return builder;
    }
}
