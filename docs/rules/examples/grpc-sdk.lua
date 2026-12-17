-- Клиент объявлен только в общей библиотеке (SDK): связь рисуем от каждого сервиса, который этот SDK подключил.
-- Имя клиента и сервиса отличаются суффиксом — нормализуем ключ.
link {
  from = facts.grpc_client
    :where { project = "*.Sdk" }
    :key(function(f) return (f.value:gsub("Client$", "")) end)
    :users(),
  to   = facts.grpc_server,
  kind = "grpc",
  inferred = true,          -- на схеме — пунктиром, как догадка
}
