namespace RemoteDesktop.Maui.Services;

/// <summary>Asks for the 6-digit authenticator code when the PC has two-step verification on.</summary>
public static class OtpPrompt
{
    public static Task<string?> AskAsync() => MainThread.InvokeOnMainThreadAsync(async () =>
    {
        Page? page = Application.Current?.MainPage;
        if (page is Shell sh && sh.CurrentPage is { } cur) page = cur;
        if (page?.Navigation.ModalStack.LastOrDefault() is { } modal) page = modal;   // e.g. the open session
        if (page is NavigationPage nav && nav.CurrentPage is { } top) page = top;
        if (page is null) return null;
        return await page.DisplayPromptAsync(
            "Verifikasi dua langkah",
            "PC ini meminta kode 6 digit dari aplikasi authenticator (Google/Microsoft Authenticator).",
            accept: "Masuk", cancel: "Batal", placeholder: "123456", maxLength: 6, keyboard: Keyboard.Numeric);
    });
}
