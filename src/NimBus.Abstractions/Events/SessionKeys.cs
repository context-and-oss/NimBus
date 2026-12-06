using System;
using System.Reflection;

namespace NimBus.Core.Events;

/// <summary>
/// Shared rules for session keys: attribute lookup, property resolution,
/// presence detection, and empty-GUID guards.
/// </summary>
public static class SessionKeys
{
    /// <summary>The session-key attribute of <paramref name="eventClass"/>, or null.</summary>
    /// <param name="eventClass">The event class.</param>
    public static SessionKeyAttribute? GetAttribute(Type? eventClass) =>
        eventClass?.GetCustomAttribute<SessionKeyAttribute>(inherit: true);

    /// <summary>
    /// True when <paramref name="eventClass"/> explicitly provides a session key: it carries
    /// <see cref="SessionKeyAttribute"/>, or overrides <see cref="Event.GetSessionId"/>.
    /// </summary>
    /// <param name="eventClass">The event class.</param>
    public static bool IsProvidedBy(Type? eventClass)
    {
        if (eventClass is null)
            return false;
        if (GetAttribute(eventClass) is not null)
            return true;

        var method = eventClass.GetMethod(nameof(Event.GetSessionId), BindingFlags.Public | BindingFlags.Instance, Type.EmptyTypes);
        return method is not null && method.DeclaringType != typeof(Event) && typeof(IEvent).IsAssignableFrom(eventClass);
    }

    /// <summary>
    /// The property <see cref="SessionKeyAttribute"/> names on <paramref name="eventClass"/>,
    /// or null without the attribute. Throws when the property is missing, unreadable, or indexed.
    /// </summary>
    /// <param name="eventClass">The event class.</param>
    /// <exception cref="InvalidOperationException">The named property is not usable as a session key.</exception>
    public static PropertyInfo? ResolveProperty(Type eventClass)
    {
        ArgumentNullException.ThrowIfNull(eventClass);
        var attribute = GetAttribute(eventClass);
        if (attribute is null)
            return null;

        var error = DescribePropertyProblem(eventClass, attribute.PropertyName, out var property);
        if (error is not null)
            throw new InvalidOperationException(error);
        return property;
    }

    /// <summary>
    /// Why the property <paramref name="propertyName"/> of <paramref name="eventClass"/> cannot
    /// be used as a session key, or null when it can.
    /// </summary>
    /// <param name="eventClass">The event class.</param>
    /// <param name="propertyName">The property the attribute names.</param>
    /// <param name="property">The resolved property, when it exists.</param>
    public static string? DescribePropertyProblem(Type eventClass, string propertyName, out PropertyInfo? property)
    {
        ArgumentNullException.ThrowIfNull(eventClass);
        if (string.IsNullOrWhiteSpace(propertyName))
        {
            property = null;
            return $"[SessionKey] on {eventClass.Name} must name a property.";
        }

        property = eventClass.GetProperty(propertyName, BindingFlags.Public | BindingFlags.Instance);
        if (property is null)
            return $"[SessionKey(\"{propertyName}\")] on {eventClass.Name} references a property that does not exist.";
        if (!property.CanRead || property.GetIndexParameters().Length > 0)
            return $"[SessionKey(\"{propertyName}\")] on {eventClass.Name} references a property that cannot be read as a session key.";
        return null;
    }

    /// <summary>
    /// True when <paramref name="sessionId"/> parses as <see cref="Guid.Empty"/>
    /// (<c>00000000-0000-0000-0000-000000000000</c>).
    /// </summary>
    /// <param name="sessionId">The session identifier to inspect.</param>
    public static bool IsEmptyGuid(string? sessionId) =>
        !string.IsNullOrWhiteSpace(sessionId)
        && Guid.TryParse(sessionId.AsSpan().Trim(), out var parsed)
        && parsed == Guid.Empty;
}
