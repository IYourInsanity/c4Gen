script {
  title = "Функции для проверки обработчиков",
  type = "library",
}

function count_lines(text)
  local _, n = text:gsub("\n", "\n")
  return n + 1
end

-- src/Services/History/... и "history"
function in_service(path, service)
  return path:lower():find("/services/" .. service:lower() .. "/", 1, true) ~= nil
end
