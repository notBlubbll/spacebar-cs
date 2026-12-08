// SPDX-License-Identifier: AGPL-3.0-or-later
// EF Core 9's SQL Server provider has no EF.Functions.JsonValue. This maps that call to the
// built-in JSON_VALUE so queries written against it translate. It is a translator, not a
// DbFunction: a DbFunctions parameter cannot be mapped as a store type.
using System.Collections.Generic;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Query.SqlExpressions;
using Microsoft.Extensions.DependencyInjection;

namespace Spacebar.Server;

internal static class SqlJson
{
    internal static string? JsonValue(this DbFunctions _, string? expression, string path)
        => throw new InvalidOperationException("JSON_VALUE is translated to SQL.");

    internal static DbContextOptionsBuilder<TContext> UseSqlJson<TContext>(this DbContextOptionsBuilder<TContext> options) where TContext : DbContext
        => (DbContextOptionsBuilder<TContext>)UseSqlJson((DbContextOptionsBuilder)options);

    internal static DbContextOptionsBuilder UseSqlJson(this DbContextOptionsBuilder options)
    {
        ((IDbContextOptionsBuilderInfrastructure)options).AddOrUpdateExtension(new Extension());
        return options;
    }

    private sealed class Extension : IDbContextOptionsExtension
    {
        public DbContextOptionsExtensionInfo Info { get; } = null!;
        private ExtensionInfo? info;
        DbContextOptionsExtensionInfo IDbContextOptionsExtension.Info => info ??= new ExtensionInfo(this);

        public void ApplyServices(IServiceCollection services) =>
            services.AddSingleton<IMethodCallTranslatorPlugin, Plugin>();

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

        public SqlExpression? Translate(SqlExpression? instance, System.Reflection.MethodInfo method, IReadOnlyList<SqlExpression> arguments, IDiagnosticsLogger<DbLoggerCategory.Query> logger)
        {
            if (method != Method) return null;
            var args = arguments.Count >= 2 ? arguments.TakeLast(2).ToArray() : arguments;
            return new SqlFunctionExpression("JSON_VALUE", args, nullable: true, argumentsPropagateNullability: [true, false], typeof(string), typeMapping: null);
        }
    }
}
