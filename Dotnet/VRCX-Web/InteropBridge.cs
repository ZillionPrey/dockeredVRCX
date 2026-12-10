using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace VRCXWeb
{
    /// <summary>
    /// Generic bridge that mirrors the node-api-dotnet call surface used by Electron:
    /// the frontend invokes <c>callDotNetMethod(className, methodName, args)</c> and this
    /// resolves <c>VRCX.&lt;className&gt;</c> types, instantiates them once (like
    /// InteropApi.js does) and invokes methods by name with JSON-converted arguments.
    /// </summary>
    public sealed class InteropBridge
    {
        private readonly ConcurrentDictionary<string, object> _instances = new(StringComparer.Ordinal);
        private readonly Assembly _vrcxAssembly;

        public InteropBridge()
        {
            _vrcxAssembly = typeof(VRCX.Program).Assembly;
        }

        public object GetInstance(string className)
        {
            return _instances.GetOrAdd(className, name =>
            {
                var type = _vrcxAssembly.GetType("VRCX." + name, throwOnError: false)
                    ?? throw new InvalidOperationException($"Unknown VRCX class '{name}'");
                return Activator.CreateInstance(type)
                    ?? throw new InvalidOperationException($"Could not instantiate VRCX class '{name}'");
            });
        }

        /// <summary>
        /// Invokes <c>instance.methodName(args...)</c>, awaiting Task results, and
        /// returns the result as a JToken suitable for JSON serialization.
        /// </summary>
        public async Task<JToken> InvokeAsync(string className, string methodName, JArray? args)
        {
            var instance = GetInstance(className);
            var type = instance.GetType();
            var argumentList = args ?? new JArray();

            var method = ResolveMethod(type, methodName, argumentList);
            if (method == null)
                throw new MissingMethodException($"{type.Name}.{methodName} with {argumentList.Count} argument(s)");

            var parameters = method.GetParameters();
            var values = new object?[parameters.Length];
            for (var i = 0; i < parameters.Length; i++)
            {
                values[i] = i < argumentList.Count
                    ? ConvertArgument(argumentList[i], parameters[i].ParameterType)
                    : GetDefaultValue(parameters[i]);
            }

            object? result;
            try
            {
                result = method.Invoke(instance, values);
            }
            catch (TargetInvocationException ex)
            {
                throw ex.InnerException ?? ex;
            }

            if (result is Task task)
            {
                await task.ConfigureAwait(false);
                result = task.GetType().GetProperty("Result")?.GetValue(task);
            }

            if (result == null)
                return JValue.CreateNull();

            try
            {
                return JToken.FromObject(result, JsonSerializer.CreateDefault());
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException($"Failed to serialize result of {type.Name}.{methodName}: {ex.Message}", ex);
            }
        }

        private static MethodInfo? ResolveMethod(Type type, string methodName, IList<JToken> args)
        {
            var candidates = type
                .GetMethods(BindingFlags.Public | BindingFlags.Instance)
                .Where(m => m.Name == methodName && !m.IsGenericMethodDefinition)
                .ToList();

            if (candidates.Count == 0)
                return null;
            if (candidates.Count == 1)
                return candidates[0];

            // exact parameter count match preferred
            var exact = candidates.Where(m => m.GetParameters().Length == args.Count).ToList();
            if (exact.Count > 0)
            {
                foreach (var candidate in exact)
                {
                    if (CanBeConverted(candidate.GetParameters(), args))
                        return candidate;
                }

                return exact[0];
            }

            // allow calling with fewer arguments than parameters when the rest are optional
            var withDefaults = candidates
                .Where(m =>
                {
                    var ps = m.GetParameters();
                    return ps.Length >= args.Count &&
                        ps.Skip(args.Count).All(p => p.HasDefaultValue || !p.ParameterType.IsValueType);
                })
                .OrderBy(m => m.GetParameters().Length)
                .ToList();

            return withDefaults.Count > 0 ? withDefaults[0] : null;
        }

        private static bool CanBeConverted(ParameterInfo[] parameters, IList<JToken> args)
        {
            try
            {
                for (var i = 0; i < parameters.Length; i++)
                    ConvertArgument(args[i], parameters[i].ParameterType);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static object? GetDefaultValue(ParameterInfo parameter)
        {
            if (parameter.HasDefaultValue)
                return parameter.DefaultValue;
            return parameter.ParameterType.IsValueType ? Activator.CreateInstance(parameter.ParameterType) : null;
        }

        private static object? ConvertArgument(JToken? token, Type targetType)
        {
            var underlying = Nullable.GetUnderlyingType(targetType) ?? targetType;

            if (token == null || token.Type == JTokenType.Null || token.Type == JTokenType.Undefined)
            {
                if (targetType.IsValueType && Nullable.GetUnderlyingType(targetType) == null)
                    return Activator.CreateInstance(targetType);
                return null;
            }

            // byte[] arrives base64-encoded (same convention as SQLite.ExecuteJson responses)
            if (underlying == typeof(byte[]))
                return Convert.FromBase64String(token.Value<string>() ?? string.Empty);

            if (underlying.IsEnum)
            {
                if (token.Type == JTokenType.Integer)
                    return Enum.ToObject(underlying, token.Value<long>());
                return Enum.Parse(underlying, token.Value<string>()!, ignoreCase: true);
            }

            if (IsSimpleType(underlying))
                return ConvertScalar(token, underlying);

            // dictionaries, lists and POCOs are handled by Newtonsoft
            return token.ToObject(underlying, JsonSerializer.CreateDefault());
        }

        private static bool IsSimpleType(Type type)
        {
            return type.IsPrimitive
                || type == typeof(string)
                || type == typeof(decimal)
                || type == typeof(DateTime)
                || type == typeof(DateTimeOffset)
                || type == typeof(TimeSpan)
                || type == typeof(Guid)
                || type == typeof(Uri);
        }

        private static object ConvertScalar(JToken token, Type type)
        {
            if (type == typeof(string))
                return token.Type == JTokenType.String ? token.Value<string>()! : token.ToString();

            if (type == typeof(bool))
                return token.Value<bool>();

            if (type == typeof(char))
                return token.Value<char>();

            if (type == typeof(DateTime))
                return token.Value<DateTime>();

            if (type == typeof(DateTimeOffset))
                return token.Value<DateTimeOffset>();

            if (type == typeof(TimeSpan))
                return token.Value<TimeSpan>();

            if (type == typeof(Guid))
                return Guid.Parse(token.Value<string>()!);

            if (type == typeof(Uri))
                return new Uri(token.Value<string>()!, UriKind.RelativeOrAbsolute);

            // numeric conversions; JS only sends doubles, so route through the raw value
            var raw = token.Type == JTokenType.Float || token.Type == JTokenType.Integer
                ? token.Value<double>()
                : token.Value<object>();

            if (type == typeof(double) || type == typeof(float))
                return Convert.ChangeType(raw, type, CultureInfo.InvariantCulture);

            if (raw is IConvertible)
                return Convert.ChangeType(raw, type, CultureInfo.InvariantCulture);

            return token.ToObject(type, JsonSerializer.CreateDefault());
        }
    }
}
