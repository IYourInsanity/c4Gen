-- Доменные события живут внутри сервиса: связей между контейнерами не дают и в DIAG006 не попадают.
-- Объявления пишутся в начале файла, до первой выборки.
classify_messages {
  domain      = { "*DomainEvent", "*.Domain.*" },
  integration = { "*IntegrationEvent" },   -- исключения из domain
}
