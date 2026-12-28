script {
  title = "Шаблон обработчика интеграционных событий",
  type = "template",
  run = { "analyze" },
  applies = { files = { "**/*IntegrationEventHandler.cs" } },
}

template {
  text = file "IntegrationEventPattern.cs.tpl",

  -- Куда создавать новый обработчик
  path = "{{project_dir}}/{{event}}IntegrationEventHandler.cs",

  -- Чем заполнить места в новом файле, если значение не указано
  parts = {
    body = "throw new NotImplementedException();",
  },

  rules = {
    { id = "no-save", forbid = "SaveChangesAsync(", in_part = "body",
      message = "Не вызывайте SaveChangesAsync: транзакцией управляет Wolverine" },

    { id = "no-local-time", forbid = "DateTime.Now",
      message = "Вместо DateTime.Now используйте TimeProvider" },

    { id = "one-event", forbid = "HandleAsync(", in_part = "after",
      message = "Один класс обрабатывает одно событие" },

    { id = "pass-token", check = function(f)
        local body = f.parts.body
        if body:find("await", 1, true) and not body:find("%f[%w_]token%f[^%w_]") then
          return "Передайте token в асинхронные вызовы"
        end
      end },

    { id = "short", check = function(f)
        local _, breaks = f.parts.body:gsub("\n", "\n")
        if breaks + 1 > 30 then
          return "В HandleAsync строк: " .. (breaks + 1) .. ". Вынесите логику в отдельный класс"
        end
      end },
  },
}
