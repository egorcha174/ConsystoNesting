using System.Globalization;
using Consysto.Nesting.Core;

namespace Consysto.Nesting.Desktop;

internal static class AppLoc
{
    public static string Mode { get; private set; } = "auto";

    public static bool IsEnglish => Mode switch
    {
        "en" => true,
        "ru" => false,
        _ => !CultureInfo.CurrentUICulture.TwoLetterISOLanguageName.Equals("ru", StringComparison.OrdinalIgnoreCase)
    };

    public static string ResolvedCode => IsEnglish ? "en" : "ru";

    public static event Action? Changed;

    public static void Apply(string? mode)
    {
        Mode = mode is "ru" or "en" or "auto" ? mode : "auto";
        CoreLoc.IsEnglish = IsEnglish;
        Changed?.Invoke();
    }

    public static string T(string ru, string en) => IsEnglish ? en : ru;

    public static string CleanServerMessage(string? errorCode, string? message)
    {
        if (string.Equals(errorCode, "timeout", StringComparison.OrdinalIgnoreCase))
            return T("Сервер лицензий не ответил за 20 секунд. Повторите позже или попробуйте другую сеть.",
                     "License server request timed out after 20 seconds. Please try again later or switch networks.");
        if (string.Equals(errorCode, "offline", StringComparison.OrdinalIgnoreCase))
            return T("Нет связи с сервером лицензий. Проверьте интернет и попробуйте ещё раз.",
                     "Cannot reach the license server. Check your internet connection and try again.");
        if (string.Equals(errorCode, "invalid_response", StringComparison.OrdinalIgnoreCase))
            return T("Сервер вернул неожиданный ответ. Повторите позже или обратитесь в поддержку.",
                     "Unexpected response from license server. Please try again later or contact support.");

        if (!string.IsNullOrWhiteSpace(message))
        {
            int sep = message.IndexOf(" / ", StringComparison.Ordinal);
            if (sep > 0)
            {
                string ruPart = message[..sep].Trim();
                string enPart = message[(sep + 3)..].Trim();
                if (!string.IsNullOrEmpty(ruPart) && !string.IsNullOrEmpty(enPart))
                    return IsEnglish ? enPart : ruPart;
            }
            return message;
        }

        return errorCode ?? "";
    }
}
