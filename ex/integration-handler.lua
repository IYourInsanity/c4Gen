-- 1. Метаданные: что это за скрипт, когда и к каким файлам применяется
script {
  title = "Обработчик интеграционного события",
  type = "template",
  enabled = true,
  run = { "analyze" },
  applies = {
    files = { "src/Services/**/*Handler.cs" },
    except = { "**/Features/**", "**/*.g.cs" },
  },
  tags = { "wolverine", "события" },
}

-- 2. Общие функции из включённого скрипта type = "library"
use "handlers"

template {
  -- 3. Структура: соседний файл, язык берётся из окончания .cs.tpl
  text = file "integration-handler.cs.tpl",

  -- 4. Куда создавать новый файл. Без path шаблон только проверяет
  path = "{{project_dir}}/{{event}}Handler.cs",

  -- 5. Чем заполнить свободные места в новом файле
  parts = {
    usings = "using Acme.Shared.Contracts;\nusing Microsoft.Extensions.Logging;",
    namespace = "Acme.History.Api",
    body = "logger.LogInformation(\"Получено {Event}\", message.GetType().Name);",
  },

  -- 6. Правила. Работают, когда структура совпала
  rules = {
    -- запрет в одном месте
    { id = "no-save", forbid = "SaveChangesAsync(", in_part = "body",
      message = "Транзакцией управляет Wolverine" },

    -- запрет во всём файле
    { id = "no-local-time", forbid = "DateTime.Now",
      message = "Используйте TimeProvider" },

    -- обязательный фрагмент
    { id = "log", require = "logger.LogInformation(", in_part = "body",
      message = "Запишите получение события в журнал" },

    -- своя проверка: имена, места, путь, текст файла
    { id = "queue", check = function(f)
        if not in_service(f.path, f.service) then
          return "Очередь " .. f.service .. " не относится к папке сервиса"
        end
      end },

    { id = "short", check = function(f)
        local n = count_lines(f.parts.body)
        if n > 20 then return "Вынесите логику: в Handle строк " .. n end
      end },

    -- своя проверка по фактам, которые c4gen собрал из кода
    { id = "published", check = function(f)
        if facts.message_publish:where { value = f.event }:count() == 0 then
          return "Событие " .. f.event .. " никто не публикует"
        end
      end },
  },
}
