using System.Collections;
using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.ExceptionServices;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.JavOrganizer;

/// <summary>
/// Bridges the Jellyfin API differences that appeared after 10.9, so a
/// single build of the plugin runs on every later server.
/// </summary>
/// <remarks>
/// <para>
/// Jellyfin is not binary-compatible across versions, but the differences
/// that matter here are narrow and were each resolved the same way: read or
/// write the member through reflection and accept whichever shape the
/// running server exposes. Doing that at runtime instead of at compile time
/// is what removes the need for a build per version.
/// </para>
/// <para>
/// The known differences covered here:
/// </para>
/// <list type="bullet">
///   <item><see cref="TaskTriggerInfo.Type"/> — string on 10.9 and 10.10,
///   the <c>TaskTriggerInfoType</c> enum from 10.11.</item>
///   <item><c>IUserManager.Users</c> — a property through 10.10, replaced by
///   <c>GetUsers()</c> in 10.11.</item>
///   <item><c>ILibraryManager.GetItemList</c> and <c>GetPeople</c> — returned
///   <c>List&lt;T&gt;</c> through 10.11 and <c>IReadOnlyList&lt;T&gt;</c> from
///   12.0. A return-type change is invisible at compile time but breaks the
///   call with <c>MissingMethodException</c> at runtime.</item>
///   <item><see cref="PersonInfo.Type"/> — a string on 10.8, the
///   <c>PersonKind</c> enum from 10.9, and that enum moved namespaces again
///   in 12.1, so it is never named directly.</item>
///   <item><c>IUserDataManager.GetUserDataBatch(items, user)</c> — new in
///   Jellyfin 12.4; absent on 10.8/10.9, where callers use per-item
///   <c>GetUserData</c> instead (optional API, no warning when absent).</item>
/// </list>
/// <para>
/// Reflection misses are logged once per distinct helper/type/reason key at
/// Warning level, and only when a public helper actually runs out of shapes to
/// try (for example neither <c>Users</c> nor <c>GetUsers()</c> works). An
/// alternate shape being absent while another succeeds is normal and never
/// warns. Messages contain only type and member names — never arguments, URLs
/// or other runtime values.
/// </para>
/// <para>
/// Method and property invocations unwrap <see cref="TargetInvocationException"/>
/// and rethrow the real inner exception through
/// <see cref="ExceptionDispatchInfo"/>, so callers see the exception the
/// server method actually raised.
/// </para>
/// </remarks>
internal static class JavApiCompat
{
    // One-time warning ledger: "ApiCompat:{helper}:{targetType.Name}:{reason}".
    private static readonly ConcurrentDictionary<string, byte> LoggedWarnings = new(StringComparer.Ordinal);

    /// <summary>
    /// Test hook: clears the one-time warning keys so a test can observe a
    /// helper's warning again. Production never calls this.
    /// </summary>
    internal static void ResetForTests()
    {
        LoggedWarnings.Clear();
    }

    /// <summary>
    /// Creates a trigger that fires once a day at the given local time.
    /// </summary>
    /// <param name="timeOfDay">Time of day in the server's local time.</param>
    /// <returns>A trigger configured for a daily run.</returns>
    internal static TaskTriggerInfo DailyTrigger(TimeSpan timeOfDay)
    {
        var trigger = new TaskTriggerInfo();
        SetTriggerType(trigger, "DailyTrigger");
        trigger.TimeOfDayTicks = timeOfDay.Ticks;
        return trigger;
    }

    /// <summary>
    /// Creates a trigger that fires repeatedly, every <paramref name="interval"/>.
    /// </summary>
    /// <param name="interval">Time between runs.</param>
    /// <returns>A trigger configured for a repeating run.</returns>
    internal static TaskTriggerInfo IntervalTrigger(TimeSpan interval)
    {
        var trigger = new TaskTriggerInfo();
        SetTriggerType(trigger, "IntervalTrigger");
        trigger.IntervalTicks = interval.Ticks;
        return trigger;
    }

    /// <summary>
    /// Reads the items a library query matches, without binding to the
    /// collection type the server returns.
    /// </summary>
    /// <param name="libraryManager">The server's library manager.</param>
    /// <param name="query">The query to run.</param>
    /// <returns>The matching items, in the order the server returned them (empty when the member is missing or has an unusable shape; a one-time warning is logged).</returns>
    internal static IEnumerable<BaseItem> GetItemList(object libraryManager, InternalItemsQuery query)
        => TryGetItemList(libraryManager, query, out var items, out _) ? items : Enumerable.Empty<BaseItem>();

    /// <summary>
    /// Reads the items a library query matches and reports whether the query
    /// actually succeeded. Callers that delete data based on the result must
    /// use this Try form: an empty result from an unavailable/mismatched API
    /// must never be indistinguishable from a genuinely empty library.
    /// </summary>
    /// <param name="libraryManager">The server's library manager.</param>
    /// <param name="query">The query to run.</param>
    /// <param name="items">The matching items, or an empty list on failure.</param>
    /// <param name="failure">Reason the query was unavailable or malformed, or empty on success.</param>
    /// <returns><c>true</c> when the server returned a readable item sequence.</returns>
    internal static bool TryGetItemList(object libraryManager, InternalItemsQuery query, out IReadOnlyList<BaseItem> items, out string failure)
    {
        if (!TryInvoke(libraryManager, "GetItemList", [typeof(InternalItemsQuery)], [query], out var result, out var invokeFailure))
        {
            failure = invokeFailure;
            WarnOnce("GetItemList", libraryManager.GetType().Name, "GetItemList", failure);
            items = Array.Empty<BaseItem>();
            return false;
        }

        if (result is IEnumerable<BaseItem> found)
        {
            items = found as IReadOnlyList<BaseItem> ?? found.ToList();
            failure = string.Empty;
            return true;
        }

        WarnOnce("GetItemList", libraryManager.GetType().Name, "GetItemList", "result is not IEnumerable<BaseItem>");
        items = Array.Empty<BaseItem>();
        failure = "result is not IEnumerable<BaseItem>";
        return false;
    }

    /// <summary>
    /// Reads the people credited on an item, without binding to the
    /// collection type the server returns.
    /// </summary>
    /// <param name="libraryManager">The server's library manager.</param>
    /// <param name="item">The item to read credits from.</param>
    /// <returns>The credited people (empty when the member is missing or has an unusable shape; a one-time warning is logged).</returns>
    internal static IEnumerable<PersonInfo> GetPeople(object libraryManager, BaseItem item)
    {
        if (!TryInvoke(libraryManager, "GetPeople", [typeof(BaseItem)], [item], out var result, out var failure))
        {
            WarnOnce("GetPeople", libraryManager.GetType().Name, "GetPeople", failure);
            return Enumerable.Empty<PersonInfo>();
        }

        if (result is IEnumerable<PersonInfo> people)
        {
            return people;
        }

        WarnOnce("GetPeople", libraryManager.GetType().Name, "GetPeople", "result is not IEnumerable<PersonInfo>");
        return Enumerable.Empty<PersonInfo>();
    }

    /// <summary>
    /// Reads the people already recorded on a metadata result, without
    /// binding to the collection type the server returns.
    /// </summary>
    /// <param name="result">The metadata result being built.</param>
    /// <returns>The people recorded so far (empty when the property is missing, null or unusable; a one-time warning is logged for missing/unusable shapes).</returns>
    internal static IEnumerable<PersonInfo> GetPeople(object result)
    {
        var type = result.GetType();
        var property = type.GetProperty("People");
        if (property is null)
        {
            WarnOnce("GetPeople", type.Name, "People", "property missing");
            return Enumerable.Empty<PersonInfo>();
        }

        object? value;
        try
        {
            value = GetPropertyValue(property, result);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
        {
            WarnOnce("GetPeople", type.Name, "People", "property could not be read");
            return Enumerable.Empty<PersonInfo>();
        }

        if (value is null)
        {
            // A present People property that is still null simply has no
            // credits yet; that is a normal state, not a compatibility gap.
            return Enumerable.Empty<PersonInfo>();
        }

        if (value is not IEnumerable raw)
        {
            WarnOnce("GetPeople", type.Name, "People", "value is not IEnumerable");
            return Enumerable.Empty<PersonInfo>();
        }

        var people = new List<PersonInfo>();
        foreach (var entry in raw)
        {
            if (entry is PersonInfo person)
            {
                people.Add(person);
            }
            else
            {
                WarnOnce("GetPeople", type.Name, "People", "value contains a non-PersonInfo element");
                return Enumerable.Empty<PersonInfo>();
            }
        }

        return people;
    }

    /// <summary>
    /// Reports whether a credited person is a director, whatever type the
    /// role property holds.
    /// </summary>
    /// <param name="person">The credited person.</param>
    /// <returns><c>true</c> when the credit is a director.</returns>
    internal static bool IsDirector(PersonInfo person)
    {
        return string.Equals(PersonRole(person), "Director", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Builds a person credit carrying the role, without naming the type of
    /// the role property. A missing or unsupported role shape is logged once
    /// and yields the person without a role rather than throwing.
    /// </summary>
    /// <param name="name">The person's name.</param>
    /// <param name="isActor"><c>true</c> for a performer, <c>false</c> for crew.</param>
    /// <returns>The person credit.</returns>
    internal static PersonInfo PersonWithRole(string name, bool isActor)
    {
        var person = new PersonInfo { Name = name };
        var property = typeof(PersonInfo).GetProperty(nameof(PersonInfo.Type));
        var role = isActor ? "Actor" : "Director";

        if (property is null)
        {
            WarnOnce("PersonWithRole", nameof(PersonInfo), "Type", "property missing");
            return person;
        }

        if (property.PropertyType == typeof(string))
        {
            try
            {
                property.SetValue(person, role);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
            {
                WarnOnce("PersonWithRole", nameof(PersonInfo), "Type", "value could not be assigned");
            }

            return person;
        }

        if (property.PropertyType.IsEnum)
        {
            try
            {
                property.SetValue(person, Enum.Parse(property.PropertyType, role));
            }
            catch (Exception ex) when (ex is ArgumentException or OverflowException)
            {
                WarnOnce("PersonWithRole", nameof(PersonInfo), "Type", "enum value not supported");
            }
            catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
            {
                WarnOnce("PersonWithRole", nameof(PersonInfo), "Type", "value could not be assigned");
            }

            return person;
        }

        WarnOnce("PersonWithRole", nameof(PersonInfo), "Type", "unsupported property type");
        return person;
    }

    /// <summary>
    /// Reads the users the server knows about. 10.9 and 10.10 expose them as
    /// an <c>IUserManager.Users</c> property; 10.11 replaced it with
    /// <c>GetUsers()</c>. Either shape succeeding is normal and never warns;
    /// a one-time warning is logged only when neither yields an enumerable.
    /// </summary>
    /// <remarks>
    /// The elements are deliberately untyped. The user type is not named so
    /// the assembly never has to reference it, which is what keeps a single
    /// build valid across the versions that moved it around.
    /// </remarks>
    /// <param name="userManager">The server's user manager.</param>
    /// <returns>Every configured user.</returns>
    internal static IEnumerable<object> GetUsers(object userManager)
    {
        var type = userManager.GetType();

        var property = type.GetProperty("Users");
        if (property is not null)
        {
            try
            {
                if (GetPropertyValue(property, userManager) is IEnumerable users)
                {
                    return users.Cast<object>();
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
            {
                // Fall through to the method shape; only warn if that fails too.
            }
        }

        if (TryInvoke(userManager, "GetUsers", [], [], out var result, out _) && result is IEnumerable methodUsers)
        {
            return methodUsers.Cast<object>();
        }

        WarnOnce("GetUsers", type.Name, "Users/GetUsers", "neither Users property nor GetUsers() yielded an enumerable");
        return Enumerable.Empty<object>();
    }

    /// <summary>
    /// Reads user-item data for many items in one server call where the
    /// running Jellyfin supports it (12.4+: <c>IUserDataManager.GetUserDataBatch(items, user)</c>).
    /// </summary>
    /// <remarks>
    /// Only public instance methods named <c>GetUserDataBatch</c> with exactly
    /// two parameters are considered: the first must accept a
    /// <c>List&lt;BaseItem&gt;</c>, the second must accept <paramref name="rawUser"/>.
    /// When several overloads match, the one with the most exact parameter
    /// types wins, then the lowest metadata token (deterministic).
    /// </remarks>
    /// <param name="userDataManager">The server's user-data manager.</param>
    /// <param name="rawUser">The untyped user object.</param>
    /// <param name="items">Items to read data for.</param>
    /// <returns>The map from item id to user-item data, or <c>null</c> when the server has no batch API (silent on 10.8/10.9) or the call failed/was unusable (a one-time warning is logged for an existing-but-broken API).</returns>
    internal static IReadOnlyDictionary<Guid, UserItemData>? TryGetUserDataBatch(object userDataManager, object rawUser, IReadOnlyList<BaseItem> items)
    {
        if (userDataManager is null || rawUser is null || items is null)
        {
            return null;
        }

        var type = userDataManager.GetType();
        var batchItems = new List<BaseItem>(items.Cast<BaseItem>());
        var namedMethods = type.GetMethods(BindingFlags.Public | BindingFlags.Instance)
            .Where(m => string.Equals(m.Name, "GetUserDataBatch", StringComparison.Ordinal))
            .ToList();

        if (namedMethods.Count == 0)
        {
            // Jellyfin 10.8/10.9 have no batch API at all: an optional API
            // being absent is normal, never a warning.
            return null;
        }

        var candidates = namedMethods
            .Where(m => m.GetParameters().Length == 2)
            .Where(m =>
            {
                var parameters = m.GetParameters();
                return parameters[0].ParameterType.IsAssignableFrom(typeof(List<BaseItem>))
                    && parameters[1].ParameterType.IsInstanceOfType(rawUser);
            })
            .OrderBy(m => m.GetParameters()[0].ParameterType == typeof(List<BaseItem>) ? 0 : 1)
            .ThenBy(m => m.GetParameters()[1].ParameterType == rawUser.GetType() ? 0 : 1)
            .ThenBy(m => m.MetadataToken)
            .ToList();

        if (candidates.Count == 0)
        {
            WarnOnce("GetUserDataBatch", type.Name, "GetUserDataBatch", "no overload matches (List<BaseItem>, user)");
            return null;
        }

        object? result;
        try
        {
            result = candidates[0].Invoke(userDataManager, [batchItems, rawUser]);
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            if (ex.InnerException is OperationCanceledException)
            {
                ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
            }

            WarnOnce("GetUserDataBatch", type.Name, "GetUserDataBatch", $"invocation failed ({ex.InnerException.GetType().Name})");
            return null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
        {
            WarnOnce("GetUserDataBatch", type.Name, "GetUserDataBatch", $"invocation failed ({ex.GetType().Name})");
            return null;
        }

        if (result is IReadOnlyDictionary<Guid, UserItemData> batch)
        {
            return batch;
        }

        WarnOnce("GetUserDataBatch", type.Name, "GetUserDataBatch", "result is not IReadOnlyDictionary<Guid, UserItemData>");
        return null;
    }

    /// <summary>
    /// Reads a person's role as text, whatever type the property holds.
    /// </summary>
    /// <param name="person">The credited person.</param>
    /// <returns>The role, or <c>null</c> when it cannot be read.</returns>
    private static string? PersonRole(PersonInfo person)
    {
        var property = typeof(PersonInfo).GetProperty(nameof(PersonInfo.Type));
        if (property is null)
        {
            WarnOnce("PersonRole", nameof(PersonInfo), "Type", "property missing");
            return null;
        }

        object? value;
        try
        {
            value = GetPropertyValue(property, person);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException and not OperationCanceledException)
        {
            WarnOnce("PersonRole", nameof(PersonInfo), "Type", "property could not be read");
            return null;
        }

        if (value is null)
        {
            return null;
        }

        var isSupported = property.PropertyType == typeof(string) || property.PropertyType.IsEnum;
        if (!isSupported)
        {
            WarnOnce("PersonRole", nameof(PersonInfo), "Type", "unsupported property type");
        }

        return value.ToString();
    }

    /// <summary>
    /// Invokes a public instance method by exact name and parameter types.
    /// A <see cref="TargetInvocationException"/> is unwrapped and the inner
    /// exception rethrown so callers see the real failure. Missing methods are
    /// reported through <paramref name="failure"/> instead of throwing, so
    /// each public helper can decide whether an absent alternate shape is a
    /// compatibility gap worth warning about.
    /// </summary>
    /// <param name="target">The instance to call on.</param>
    /// <param name="name">The method name.</param>
    /// <param name="parameterTypes">Exact parameter types to match.</param>
    /// <param name="arguments">The arguments to pass.</param>
    /// <param name="result">The method's return value on success.</param>
    /// <param name="failure">Why the call did not happen ("method missing") when <c>false</c> is returned.</param>
    /// <returns><c>true</c> when the method was found and invoked; <c>false</c> when no such method exists.</returns>
    private static bool TryInvoke(object target, string name, Type[] parameterTypes, object?[] arguments, out object? result, out string failure)
    {
        result = null;
        var method = target.GetType().GetMethod(name, BindingFlags.Public | BindingFlags.Instance, binder: null, types: parameterTypes, modifiers: null);
        if (method is null)
        {
            failure = "method missing";
            return false;
        }

        failure = string.Empty;
        try
        {
            result = method.Invoke(target, arguments);
            return true;
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
            throw; // unreachable: Throw rethrows the captured exception.
        }
    }

    /// <summary>
    /// Reads a property and unwraps <see cref="TargetInvocationException"/> so
    /// a throwing getter surfaces its real exception.
    /// </summary>
    /// <param name="property">The property to read.</param>
    /// <param name="target">The instance to read from.</param>
    /// <returns>The property value.</returns>
    private static object? GetPropertyValue(PropertyInfo property, object target)
    {
        try
        {
            return property.GetValue(target);
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
            throw; // unreachable: Throw rethrows the captured exception.
        }
    }

    /// <summary>
    /// Logs one compatibility warning per distinct helper/type/reason key.
    /// The message contains only type and member names — never arguments, URLs
    /// or other runtime values — and logging failures are swallowed so
    /// diagnostics can never break a metadata request.
    /// </summary>
    /// <param name="helper">Public helper that exhausted its fallbacks.</param>
    /// <param name="targetTypeName">Simple name of the inspected type.</param>
    /// <param name="member">Member name(s) involved.</param>
    /// <param name="reason">Short machine-ish reason for the key.</param>
    private static void WarnOnce(string helper, string targetTypeName, string member, string reason)
    {
        var key = $"ApiCompat:{helper}:{targetTypeName}:{reason}";
        if (!LoggedWarnings.TryAdd(key, 0))
        {
            return;
        }

        try
        {
            PluginLogger.Logger.LogWarning(
                "JavOrganizer API compatibility: {Helper} could not use {Member} on {Target} ({Reason}); using an empty/default result",
                helper,
                member,
                targetTypeName,
                reason);
        }
        catch (Exception)
        {
            // Diagnostics must never break a metadata request.
        }
    }

    /// <summary>
    /// Assigns <paramref name="typeName"/> to a trigger's type property,
    /// using whichever representation the running Jellyfin exposes. A missing
    /// property, unsupported property type or unsupported enum value is
    /// logged once and leaves the trigger's type unset rather than throwing.
    /// </summary>
    /// <param name="trigger">The trigger to configure.</param>
    /// <param name="typeName">The trigger type, e.g. "DailyTrigger".</param>
    private static void SetTriggerType(TaskTriggerInfo trigger, string typeName)
    {
        var property = typeof(TaskTriggerInfo).GetProperty(nameof(TaskTriggerInfo.Type));
        if (property is null)
        {
            WarnOnce("SetTriggerType", nameof(TaskTriggerInfo), "Type", "property missing");
            return;
        }

        try
        {
            if (property.PropertyType == typeof(string))
            {
                property.SetValue(trigger, typeName);
                return;
            }

            if (property.PropertyType.IsEnum)
            {
                property.SetValue(trigger, Enum.Parse(property.PropertyType, typeName));
                return;
            }

            WarnOnce("SetTriggerType", nameof(TaskTriggerInfo), "Type", "unsupported property type");
        }
        catch (Exception ex) when (ex is ArgumentException or OverflowException)
        {
            WarnOnce("SetTriggerType", nameof(TaskTriggerInfo), "Type", "enum value not supported");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
        {
            WarnOnce("SetTriggerType", nameof(TaskTriggerInfo), "Type", "value could not be assigned");
        }
    }
}
