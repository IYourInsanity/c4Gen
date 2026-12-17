-- gRPC без сгенерированного кода: клиенты и серверы по имени сервиса.
-- Значение факта — имя сервиса из кода: Foo.FooClient → «Foo», class X : Foo.FooBase → «Foo».
-- Посмотреть, что есть: c4gen rules facts grpc_client --where "file_not=**/obj/**"
local generated = { "**/obj/**", "**/*.Dto/**" }

local r = link {
  from  = facts.grpc_client:where { file_not = generated },
  to    = facts.grpc_server:where { file_not = generated },
  on    = "value",
  kind  = "grpc",
  title = "{value}",
}
expect(r.linked > 0, "gRPC ничего не связал — посмотрите ключи без пары в c4gen rules test")
