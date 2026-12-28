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
  id = "no-local-time",
  forbid = "DateTime.Now",
  message = "Вместо DateTime.Now используйте TimeProvider",
},
{
  id = "log-event",
  require = "logger.LogInformation(",
  in_part = "body",
  message = "Запишите получение события в журнал",
},
{
  id = "no-console",
  check = function(f)
    for _, call in ipairs({ "Console.Write", "Debug.Write", "Trace.Write" }) do
      if f.parts.body:find(call, 1, true) then
        return "Уберите " .. call .. " и пишите через logger"
      end
    end
  end,
},
{
  id = "no-swallow",
  check = function(f)
    local body = f.parts.body:gsub("//[^\n]*", "")
    if body:find("%f[%w_]catch%f[^%w_]") and not body:find("%f[%w_]throw%f[^%w_]") then
      return "catch без throw: Wolverine не узнает об ошибке и не повторит обработку"
    end
  end,
},
{
  id = "few-deps",
  check = function(f)
    local deps = f.parts.deps:gsub("%b<>", "")
    local _, commas = deps:gsub(",", "")
    if commas + 1 > 5 then
      return "Зависимостей: " .. (commas + 1) .. ", допустимо не больше 5"
    end
  end,
},
{
  id = "no-public-after",
  check = function(f)
    if f.parts.after:find("%f[%w_]public%f[^%w_]") then
      return "После HandleAsync допустимы только закрытые методы"
    end
  end,
},
{
  id = "event-published",
  check = function(f)
    if facts.message_publish:where { value = f.event }:count() == 0 then
      return "Событие " .. f.event .. " никто не публикует"
    end
  end,
},
{ id = "z-partial", forbid = "SaveChanges(", message = "НЕ ДОЛЖНО" },
    {
      id = "no-direct-savechanges",
      forbid = "SaveChangesAsync(",
      in_part = "body",
      message = "Не вызывайте SaveChangesAsync: транзакцией управляет Wolverine",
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
      id = "pass-token",
      check = function(f)
        local body = f.parts.body
        if body:find("await", 1, true) and not body:find("%f[%w_]cancellationToken%f[^%w_]") then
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
