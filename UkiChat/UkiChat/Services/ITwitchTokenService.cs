using System.Threading.Tasks;

namespace UkiChat.Services;

/// <summary>
///     Держит токен пользователя Twitch пригодным к работе. Токен живёт около 4 часов — меньше,
///     чем длится обычный эфир, — поэтому одного обновления на старте приложения недостаточно.
/// </summary>
public interface ITwitchTokenService
{
    /// <summary>
    ///     Проверяет сохранённый токен и обновляет его по refresh_token, если он протух или
    ///     истекает в ближайшее время. Возвращает true, если после вызова в базе лежит рабочий
    ///     токен с нужными scope.
    /// </summary>
    Task<bool> EnsureValidAsync();

    /// <summary>
    ///     Принудительно обновляет токен по refresh_token, не спрашивая Twitch о его валидности.
    ///     Нужен там, где о негодности токена мы узнали не от /validate, а по отказу сервиса —
    ///     например, IRC ответил «Login authentication failed».
    /// </summary>
    Task<bool> RefreshAsync();

    /// <summary>
    ///     Запускает фоновую проверку токена на всё время работы приложения. Повторный вызов
    ///     ничего не делает.
    /// </summary>
    void StartAutoRefresh();

    /// <summary>
    ///     Возвращает true (и сбрасывает флаг), если авторизация Twitch была сброшена из-за
    ///     устаревших OAuth-скоупов и системное сообщение с просьбой обновить авторизацию
    ///     уже отправлено в чат.
    /// </summary>
    bool ConsumeOutdatedScopesNotice();
}
