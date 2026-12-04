using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;

namespace NimBus.Core.Events;

public abstract class Event : IEvent, IRoutingKeyProvider
{
    public EventValidationResult TryValidate()
    {
        var validationResults = new List<ValidationResult>();
        return new EventValidationResult(Validator.TryValidateObject(this, new ValidationContext(this), validationResults, true), validationResults);
    }

    public void Validate()
    {
        Validator.ValidateObject(this, new ValidationContext(this), true);
    }

    public IEventType GetEventType() => new EventType(GetType());

    public virtual string GetSessionId()
    {
        var prop = SessionKeys.ResolveProperty(GetType());
        if (prop is null)
            return Guid.NewGuid().ToString();

        var value = prop.GetValue(this);
        if (value is null)
            return Guid.NewGuid().ToString();

        if (value is Guid guid && guid == Guid.Empty)
        {
            throw new InvalidOperationException(
                $"[SessionKey(\"{prop.Name}\")] on {GetType().Name} evaluated to Guid.Empty ({Guid.Empty}). " +
                "Set a non-empty value so unrelated events do not collapse onto a single session.");
        }

        var sessionId = value.ToString();
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            throw new InvalidOperationException(
                $"[SessionKey(\"{prop.Name}\")] on {GetType().Name} evaluated to an empty or whitespace value. " +
                "Set a non-empty session key.");
        }

        if (SessionKeys.IsEmptyGuid(sessionId))
        {
            throw new InvalidOperationException(
                $"[SessionKey(\"{prop.Name}\")] on {GetType().Name} evaluated to Guid.Empty ({Guid.Empty}). " +
                "Set a non-empty value so unrelated events do not collapse onto a single session.");
        }

        return sessionId;
    }

    /// <summary>
    /// The routing key (Spec 045): the value of the property <see cref="RoutingKeyAttribute"/>
    /// names, or null when the class has no attribute or the value is null or empty. Override
    /// to compute a key from other properties.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// The attribute names a property that is missing, not a string, or sensitive.
    /// </exception>
    public virtual string? GetRoutingKey()
    {
        var property = RoutingKeys.ResolveProperty(GetType());
        if (property is null)
            return null;

        var value = property.GetValue(this) as string;
        return string.IsNullOrEmpty(value) ? null : value;
    }
}
