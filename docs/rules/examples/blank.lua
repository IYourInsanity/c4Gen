-- Правило проекта c4gen. Справка: docs/rules/README.md; подсказки — c4gen.d.lua (c4gen rules init).
-- 1. Посмотреть факты:  c4gen rules facts grpc_client
-- 2. Проверить правило: c4gen rules test --watch --only {name}

show(facts.all:group("kind"))
