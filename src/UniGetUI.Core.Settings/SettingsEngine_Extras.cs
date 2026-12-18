using System.Net;
using System.Text.Json;
using UniGetUI.Core.Data;
using UniGetUI.Core.Logging;

namespace UniGetUI.Core.SettingsEngine;

public partial class Settings
{
    /*
     *
     *
     */

    // DisableSystemTray means closing the window quits, which has always hidden the icon too.
    // HideSystemTrayIcon only hides the icon while UniGetUI keeps running in the background.
    public static bool IsSystemTrayIconVisible() =>
        !Get(K.DisableSystemTray) && !Get(K.HideSystemTrayIcon);

    // Notifications depend on the process staying alive after the window closes, not on the
    // tray icon, so hiding the icon alone leaves them enabled.
    public static bool AreNotificationsDisabled() =>
        Get(K.DisableSystemTray) || Get(K.DisableNotifications);

    public static bool AreUpdatesNotificationsDisabled() =>
        AreNotificationsDisabled() || Get(K.DisableUpdatesNotifications);

    public static bool AreErrorNotificationsDisabled() =>
        AreNotificationsDisabled() || Get(K.DisableErrorNotifications);

    public static bool AreSuccessNotificationsDisabled() =>
        AreNotificationsDisabled() || Get(K.DisableSuccessNotifications);

    public static bool AreProgressNotificationsDisabled() =>
        AreNotificationsDisabled() || Get(K.DisableProgressNotifications);

    public static Uri? GetProxyUrl()
    {
        if (!Get(K.EnableProxy))
            return null;

        string plainUrl = GetValue(K.ProxyURL);
        Uri.TryCreate(plainUrl, UriKind.RelativeOrAbsolute, out Uri? var);
        if (Get(K.EnableProxy) && var is null)
            Logger.Warn($"Proxy setting {plainUrl} is not valid");
        return var;
    }

    private const string PROXY_RES_ID = "UniGetUI_proxy";

    public static NetworkCredential? GetProxyCredentials()
    {
        try
        {
            string username = GetValue(K.ProxyUsername);
            return username.Length is 0
                ? null
                : CoreCredentialStore.GetCredential(PROXY_RES_ID, username);
        }
        catch (Exception ex)
        {
            Logger.Error("Could not retrieve Proxy credentials");
            Logger.Error(ex);
            return null;
        }
    }

    public static void SetProxyCredentials(string username, string password)
    {
        try
        {
            SetValue(K.ProxyUsername, username);
            CoreCredentialStore.SetCredential(PROXY_RES_ID, username, password);
        }
        catch (Exception ex)
        {
            Logger.Error("Cannot save Proxy credentials");
            Logger.Error(ex);
        }
    }

    private const string CF_PROXY_EX_RES_ID = "UniGetUI_cf_proxy_ex";
    private const string CF_PROXY_EX_USERNAME = "cf-proxy-ex";

    /// <summary>
    /// The cf-proxy-ex password is kept out of the ordinary text settings and out of
    /// configuration exports, next to the existing HTTP proxy credentials.
    /// </summary>
    public static string GetCfProxyExPassword()
    {
        try
        {
            return CoreCredentialStore.GetSecret(CF_PROXY_EX_RES_ID, CF_PROXY_EX_USERNAME) ?? "";
        }
        catch (Exception ex)
        {
            Logger.Error("Could not retrieve the cf-proxy-ex password");
            Logger.Error(ex);
            return "";
        }
    }

    public static void SetCfProxyExPassword(string password)
    {
        try
        {
            if (password.Length == 0)
                CoreCredentialStore.DeleteSecret(CF_PROXY_EX_RES_ID, CF_PROXY_EX_USERNAME);
            else
                CoreCredentialStore.SetSecret(CF_PROXY_EX_RES_ID, CF_PROXY_EX_USERNAME, password);
        }
        catch (Exception ex)
        {
            Logger.Error("Cannot save the cf-proxy-ex password");
            Logger.Error(ex);
        }
    }

    public static JsonSerializerOptions SerializationOptions = new()
    {
        AllowTrailingCommas = true,
        WriteIndented = true,
    };
}
