using System.Reflection;
using Consysto.Licensing;

namespace Consysto.Nesting.Desktop;

/// <summary>
/// Шлюз лицензирования Consysto Nesting (ConsystoStore, license.consysto.pro).
/// Ключи хранятся в %APPDATA%\Consysto\licenses\nesting.lic и проверяются офлайн по ECDSA P-256.
/// </summary>
internal static class LicenseManager
{
    private static readonly Lazy<LicenseValidator> _validator = new(() =>
        new LicenseValidator(Products.Nesting, LicenseCodec.LoadPublicKey(PublicKey.Pem), BuildDate()));

    private static LicenseCheck _check = new(LicenseStatus.Missing, null);
    private static bool _read;
    private static string? _loadedKey;

    public static string MachineId => Consysto.Licensing.MachineId.Current();

    public static LicenseStatus Status { get { EnsureRead(); return _check.Status; } }
    public static LicenseCheck Check { get { EnsureRead(); return _check; } }

    /// <summary>Полный доступ открыт при действующей лицензии или пробном периоде.</summary>
    public static bool Unlocked { get { EnsureRead(); return _check.IsPaid; } }

    /// <summary>Пробный месяц доступен, когда ключа ещё нет.</summary>
    public static bool CanStartTrial { get { EnsureRead(); return _check.Status == LicenseStatus.Missing; } }

    /// <summary>Отвязать можно только привязанный купленный ключ (пробный привязан к ПК навсегда).</summary>
    public static bool CanRelease
    {
        get
        {
            EnsureRead();
            var doc = _check.Document;
            return _check.IsPaid && doc?.Machine != null && doc.Kind != LicenseKind.Trial;
        }
    }

    private static void EnsureRead()
    {
        if (!_read) { Reload(); return; }
        if (_check.IsPaid && _check.Document?.Expires is { } end)
        {
            var next = _check.Status == LicenseStatus.GracePeriod ? end + LicenseValidator.Grace : end;
            if (_validator.Value.Clock() >= next) _check = _validator.Value.Check(_loadedKey);
        }
    }

    public static void Reload()
    {
        _read = true;
        try
        {
            _loadedKey = LicenseStore.Load(Products.Nesting);
            _check = _validator.Value.Check(_loadedKey);
        }
        catch
        {
            _check = new(LicenseStatus.Missing, null);
        }
    }

    /// <summary>Активация ключа из письма или файла. Непривязанный ключ привязывается к этому ПК через сервер.</summary>
    public static async Task<string?> ActivateAsync(string? key)
    {
        key = LicenseCodec.Normalize(key ?? "");
        if (string.IsNullOrWhiteSpace(key))
            return AppLoc.T("Вставьте лицензионный ключ.", "Paste a license key.");
        var check = _validator.Value.Check(key);
        if (check.Status == LicenseStatus.NeedsActivation)
        {
            var r = await LicenseClient.ActivateAsync(key).ConfigureAwait(false);
            if (!r.Ok)
            {
                var msg = AppLoc.CleanServerMessage(r.Error, r.Message);
                return string.IsNullOrWhiteSpace(msg) ? AppLoc.T("Не удалось активировать ключ.", "Failed to activate license key.") : msg;
            }
            key = r.Key ?? "";
            check = _validator.Value.Check(key);
        }
        if (!check.IsPaid) return DescribeStatus(check);
        LicenseStore.Save(Products.Nesting, key);
        Reload();
        return null;
    }

    /// <summary>Запрос 30-дневного пробного периода с сервера (один раз на компьютер).</summary>
    public static async Task<string?> StartTrialAsync()
    {
        var r = await LicenseClient.TrialAsync(Products.Nesting).ConfigureAwait(false);
        if (!r.Ok)
        {
            var msg = AppLoc.CleanServerMessage(r.Error, r.Message);
            return string.IsNullOrWhiteSpace(msg) ? AppLoc.T("Не удалось включить пробный период.", "Failed to start trial period.") : msg;
        }
        var check = _validator.Value.Check(r.Key);
        if (!check.IsPaid) return DescribeStatus(check);
        LicenseStore.Save(Products.Nesting, r.Key!);
        Reload();
        return null;
    }

    /// <summary>Отвязать текущий компьютер на сервере и удалить локальный ключ.</summary>
    public static async Task<string?> ReleaseAsync()
    {
        var key = LicenseStore.Load(Products.Nesting);
        if (key == null) return null;
        var r = await LicenseClient.ReleaseAsync(key).ConfigureAwait(false);
        if (!r.Ok)
        {
            var msg = AppLoc.CleanServerMessage(r.Error, r.Message);
            return string.IsNullOrWhiteSpace(msg) ? AppLoc.T("Не удалось отвязать компьютер.", "Failed to release computer.") : msg;
        }
        LicenseStore.Remove(Products.Nesting);
        Reload();
        return null;
    }

    public static string ShortBadgeText()
    {
        EnsureRead();
        if (_check.IsPaid)
        {
            if (_check.IsTrial)
            {
                int left = _check.DaysLeft(DateTimeOffset.UtcNow) ?? 0;
                return AppLoc.T($"Пробный: {left} дн.", $"Trial: {left} d");
            }
            return AppLoc.T("Лицензия", "Licensed");
        }
        return _check.Status == LicenseStatus.TrialEnded
            ? AppLoc.T("Пробный истёк", "Trial ended")
            : AppLoc.T("Нет ключа", "No license");
    }

    public static string Describe()
    {
        EnsureRead();
        return DescribeStatus(_check);
    }

    public static string DescribeStatus(LicenseCheck c)
    {
        var d = c.Document;
        int? left = c.DaysLeft(DateTimeOffset.UtcNow);
        return c.Status switch
        {
            LicenseStatus.Valid or LicenseStatus.GracePeriod when d?.Kind == LicenseKind.Trial =>
                AppLoc.T($"Пробный период активен: осталось дней — {left}.", $"Trial active: {left} day(s) remaining."),
            LicenseStatus.GracePeriod =>
                AppLoc.T("Срок подписки истёк, программа работает в льготном периоде. Продлите лицензию.", "Subscription expired; running in grace period. Please renew your license."),
            LicenseStatus.Valid =>
                AppLoc.T($"Лицензия активна ({d?.Owner}){Until(d)}.", $"License active ({d?.Owner}){Until(d)}."),
            LicenseStatus.TrialEnded =>
                AppLoc.T("Пробный месяц завершён. Приобретите пожизненную лицензию на consysto.pro и вставьте ключ.", "30-day trial ended. Purchase a lifetime license at consysto.pro and paste your key."),
            LicenseStatus.Expired =>
                AppLoc.T("Срок действия лицензии истёк.", "License has expired."),
            LicenseStatus.UpdatesExpired =>
                AppLoc.T("Версия вышла после окончания срока обновлений по вашему ключу.", "This version was released after your key's update period ended."),
            LicenseStatus.WrongMachine =>
                AppLoc.T("Ключ привязан к другому компьютеру.", "License key is bound to another computer."),
            LicenseStatus.WrongProduct =>
                AppLoc.T("Этот ключ выдан для другого продукта Consysto.", "This key was issued for a different Consysto product."),
            LicenseStatus.NeedsActivation =>
                AppLoc.T("Ключ не привязан к этому компьютеру — нажмите «Активировать».", "Key is not bound to this computer — click Activate."),
            LicenseStatus.Invalid =>
                AppLoc.T("Ключ повреждён или скопирован не полностью.", "License key is corrupted or incomplete."),
            _ =>
                AppLoc.T("Лицензия не активирована. Включите бесплатный месяц или введите ключ.", "License is not activated. Start a 30-day free trial or enter a license key.")
        };
    }

    private static string Until(LicenseDocument? d) => d?.Kind switch
    {
        LicenseKind.Subscription => AppLoc.T($", подписка до {d.Expires:yyyy-MM-dd}", $", subscription until {d.Expires:yyyy-MM-dd}"),
        LicenseKind.Perpetual when d.UpdatesUntil is { } upd => AppLoc.T($", бессрочно, обновления до {upd:yyyy-MM-dd}", $", perpetual, updates until {upd:yyyy-MM-dd}"),
        _ => AppLoc.T(", бессрочно", ", perpetual")
    };

    private static DateTimeOffset BuildDate()
    {
        foreach (var a in typeof(LicenseManager).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>())
            if (a.Key == "BuildDate" && DateTimeOffset.TryParse(a.Value, out var d)) return d;
        return DateTimeOffset.MinValue;
    }
}
