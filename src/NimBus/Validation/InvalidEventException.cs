using System.ComponentModel.DataAnnotations;

namespace NimBus.Validation;

public class InvalidEventException : Exception
{
    public InvalidEventException(string eventTypeName, ValidationException validationException)
        : base($"Invalid {eventTypeName} event. {(validationException.ValidationResult.ErrorMessage ?? "Validation failed").TrimEnd('.')}. Value was: '{(validationException.Value == null ? "null" : validationException.Value.ToString())}'.", validationException)
    {

    }
}
