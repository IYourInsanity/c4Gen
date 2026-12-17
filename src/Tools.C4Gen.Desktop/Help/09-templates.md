# httpConfigTemplates — свои схемы внешних вызовов

Настройка анализатора .NET: вкладка «Анализаторы» › .NET › «Шаблоны HTTP-вызовов в конфигах» (`analyzers.dotnet.settings.httpConfigTemplates`).

Если внешние вызовы у вас описываются в appsettings по единой схеме, опишите её один раз — и c4gen найдёт все такие вызовы во всех сервисах.

## Пример

Конфиг сервиса:

```
"ExternalHttp": {
  "Routes": {
    "Scoring": {
      "Address": "https://scoring.partner.example/api",
      "IsDisabled": false,
      "Security": { "IdentityProviderAddress": "https://sso.acme.local/realms/acme" }
    }
  }
}
```

Шаблон в `c4gen.json`:

```
"httpConfigTemplates": [
  { "section": "ExternalHttp:Routes:*", "address": "Address",
    "disabled": "IsDisabled", "identityProvider": "Security:IdentityProviderAddress" }
]
```

- `section` — путь к записям; `*` — имя вызова (здесь Scoring).
- `address` — поле с адресом внутри записи.
- `disabled` — флаг: выключенные вызовы не рисуются.
- `identityProvider` — адрес IdP: появится связь «получение токена».
