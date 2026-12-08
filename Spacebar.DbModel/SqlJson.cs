// SPDX-License-Identifier: AGPL-3.0-or-later
// EF Core 9's SQL Server provider has no EF.Functions.JsonValue. This maps that call to the
// built-in JSON_VALUE so filters and projections written against it translate. It is a translator,
// not a DbFunction: a DbFunctions parameter cannot be mapped as a store type.
//
// UseSqlJson also installs the OPENJSON table-valued function (SqlOpenJson) on every context that
// opts in, by replacing the stock IModelCustomizer. That keeps SpacebarDbContext.cs — which is
// owned by the schema partials' parent — unmodified.
using System.Collections.Generic;
using System.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Query.SqlExpressions;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Spacebar.Server;

public static class SqlJson
{
    /// <summary>
    /// SQL Server JSON_VALUE(expression, path). Translates only; the path is a JSON path
    /// such as $.global_name. JSON_VALUE itself returns at most 4000 characters.
    /// </summary>
    public static string? JsonValue(this DbFunctions _, string? expression, string path)
        => throw new InvalidOperationException("JSON_VALUE is translated to SQL.");

    public static DbContextOptionsBuilder<TContext> UseSqlJson<TContext>(this DbContextOptionsBuilder<TContext> options) where TContext : DbContext
        => (DbContextOptionsBuilder<TContext>)UseSqlJson((DbContextOptionsBuilder)options);

    public static DbContextOptionsBuilder UseSqlJson(this DbContextOptionsBuilder options)
    {
        ((IDbContextOptionsBuilderInfrastructure)options).AddOrUpdateExtension(new Extension());
        return options;
    }

    private sealed class Extension : IDbContextOptionsExtension
    {
        public DbContextOptionsExtensionInfo Info => info ??= new ExtensionInfo(this);
        private ExtensionInfo? info;

        public void ApplyServices(IServiceCollection services)
        {
            services.AddSingleton<IMethodCallTranslatorPlugin, Plugin>();
            // UseSqlServer (via AddEntityFramework) TryAdds the stock customizer before a trailing
            // UseSqlJson, and TryAdds nothing if we already registered one. Either order leaves exactly
            // our customizer, which calls the stock Customize before mapping OPENJSON.
            for (var i = services.Count - 1; i >= 0; i--)
                if (services[i].ServiceType == typeof(IModelCustomizer))
                    services.RemoveAt(i);
            services.AddSingleton<IModelCustomizer, SqlExtensionsModelCustomizer>();
        }

        public void Validate(IDbContextOptions options) { }
    }

    private sealed class ExtensionInfo : DbContextOptionsExtensionInfo
    {
        public ExtensionInfo(IDbContextOptionsExtension extension) : base(extension) { }
        public override bool IsDatabaseProvider => false;
        public override string LogFragment => "SqlJson ";
        public override int GetServiceProviderHashCode() => 0;
        public override bool ShouldUseSameServiceProvider(DbContextOptionsExtensionInfo other) => other is ExtensionInfo;
        public override void PopulateDebugInfo(IDictionary<string, string> debugInfo) => debugInfo["SqlJson"] = "1";
    }

    private sealed class Plugin : IMethodCallTranslatorPlugin
    {
        public Plugin() => Translators = [new Translator()];
        public IEnumerable<IMethodCallTranslator> Translators { get; }
    }

    private sealed class Translator : IMethodCallTranslator
    {
        private static readonly System.Reflection.MethodInfo Method = typeof(SqlJson).GetMethod(nameof(JsonValue))!;
        // JSON_VALUE returns nvarchar(4000). A path literal has no mapping until we assign one, and the
        // plugin stays free of ISqlExpressionFactory: that service depends on the model, which is still
        // being built when translator plugins are first resolved.
        private static readonly RelationalTypeMapping Result = new StringTypeMapping("nvarchar(4000)", DbType.String, unicode: true, size: 4000);
        private static readonly RelationalTypeMapping Path = new StringTypeMapping("nvarchar(4000)", DbType.String, unicode: true, size: 4000);

        public SqlExpression? Translate(SqlExpression? instance, System.Reflection.MethodInfo method, IReadOnlyList<SqlExpression> arguments, IDiagnosticsLogger<DbLoggerCategory.Query> logger)
        {
            if (method != Method) return null;
            var args = arguments.Count >= 2 ? arguments.TakeLast(2).ToArray() : arguments.ToArray();
            if (args.Length != 2) return null;
            var document = Mapped(args[0], args[0].TypeMapping ?? Path);
            var path = Mapped(args[1], Path);
            return new SqlFunctionExpression(
                "JSON_VALUE",
                [document, path],
                nullable: true,
                argumentsPropagateNullability: [true, true],
                typeof(string),
                Result);
        }

        private static SqlExpression Mapped(SqlExpression expression, RelationalTypeMapping mapping)
        {
            if (expression.TypeMapping is not null) return expression;
            return expression switch
            {
                SqlConstantExpression constant => new SqlConstantExpression(constant.Value, expression.Type, mapping),
                SqlParameterExpression parameter => new SqlParameterExpression(parameter.Name, parameter.Type, mapping),
                _ => expression,
            };
        }
    }
}

/// <summary>Stock model customization plus SqlOpenJson.Map.</summary>
internal sealed class SqlExtensionsModelCustomizer : ModelCustomizer
{
    public SqlExtensionsModelCustomizer(ModelCustomizerDependencies dependencies) : base(dependencies) { }

    public override void Customize(ModelBuilder modelBuilder, DbContext context)
    {
        base.Customize(modelBuilder, context);
        SqlOpenJson.Map(modelBuilder);
    }
}