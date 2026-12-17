-- Ручные правки: то, что из кода не вывести.
relate("InternalGateway", "History", { kind = "grpc", title = "старая архитектура" })
unrelate { from = "*Gateway*", to = "resource:postgres" }   -- ложная связь шлюза с БД
tag(els "Payments", "legacy")                               -- для стилей и фильтров во view

local crm = element { id = "partner-crm", kind = "external", title = "CRM партнёра" }
relate("Payments", crm, { kind = "http", title = "клиенты" })
