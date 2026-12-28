script {
  title = "Шаблон обработчика интеграционных событий",
  type = "template",
  enabled = true,
  applies = { files = "**/*IntegrationEventHandler.cs", except = "**/obj/**" },
  tags = { "template", "events", "csharp" },
}

template {
  text = file "IntegrationEventPattern.cs.tpl",
  rules = {
    {
      id = "no-direct-savechanges",
      forbid = "SaveChangesAsync(",
      in_part = "body",
      message = "Не вызывайте SaveChangeAsync: транзакцией управляет Wolverine",
    },
    {
      id = "no-sync-wait",
      forbid = ".Result",
      in_part = "body",
      message = "Избегайте блокирующего .Result в асинхронном обработчике",
    },
    {
      id = "no-sync-getawaiter",
      forbid = ".GetAwaiter().GetResult()",
      in_part = "body",
      message = "Избегайте GetAwaiter().GetResult() - используйте await",
    },
    {
      id = "pass-token"
      check = function(f)
        local body = f.parts.body
        if body:find("await", 1, true) and not body:find("%f[%w_]cancellationToken[^%w_]") then
          return "Передайте cancellationToken в асинхронные вызовы"
        end
      end
    },
    {
      id = "short",
      check = function(f)
        local _, breaks = f.parts.body:gsub("\n", "\n")
        if breaks + 1 > 30 then
          return "В HandleAsync строк: " .. (breaks + 1) .. ". Вынесите логику в отдельный класс"
        end
      end
    }
  },
}
