using System;

namespace Netlane {
    // «Что попробовать» under an error: three checks that fit what went wrong, not the same three
    // for every error (a subscription that does not load has nothing to do with the transport).
    internal enum FailureKind { Other, Subscription, AccessDenied, Connection, Unreachable, FakeDns }

    internal static class Hints {
        internal const string FakeDnsText = "Другой VPN или прокси подменяет адреса (fake-IP 198.18.x.x), и настоящий адрес сервера узнать не удалось.";

        internal static FailureKind Classify(string message, bool accessDenied, bool fakeDns) {
            if (fakeDns) return FailureKind.FakeDns;
            if (accessDenied) return FailureKind.AccessDenied;
            string text = message ?? "";
            if (text.IndexOf("подписк", StringComparison.OrdinalIgnoreCase) >= 0 && (text.Contains("не ответил") || text.Contains("недоступен"))) return FailureKind.Subscription;
            if (text.Contains("соединение не установлено")) return FailureKind.Connection;
            return FailureKind.Other;
        }
        // The tunnel did not come up and the subscription, a plain HTTPS request without the VPN, gets no
        // answer either: this network does not reach our servers, another server or transport will not help.
        internal static FailureKind WithSubscription(FailureKind kind, string subscriptionError) {
            return kind == FailureKind.Connection && Classify(subscriptionError, false, false) == FailureKind.Subscription ? FailureKind.Unreachable : kind;
        }

        internal static string[] For(FailureKind kind) {
            switch (kind) {
                case FailureKind.Subscription: return new[] { "Подключиться через раздачу с телефона", "Перезагрузить роутер — сменится IP", "Выключить другой VPN или прокси" };
                case FailureKind.AccessDenied: return new[] { "Проверить срок и квоту подписки", "Обновить подписку", "Спросить администратора" };
                case FailureKind.Connection: return new[] { "Выбрать другой сервер", "Сменить транспорт HTTP/2 ↔ HTTP/3", "Перезагрузить роутер или сменить сеть" };
                case FailureKind.Unreachable: return new[] { "Проверить, открываются ли другие сайты", "Выключить роутер на 7 минут и включить", "Или раздать интернет с телефона" };
                case FailureKind.FakeDns: return new[] { "Выключить другой VPN или прокси", "Или сменить в нём DNS с fake-ip", "Затем нажать «Повторить»" };
                default: return new[] { "Повторить через несколько секунд", "Перезапустить Netlane", "Скопировать журнал для поддержки" };
            }
        }

        // The transport button helps only when the tunnel itself did not come up.
        internal static bool OffersTransport(FailureKind kind) { return kind == FailureKind.Connection; }
    }
}
