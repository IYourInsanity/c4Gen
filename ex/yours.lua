script { title = "yours", type = "template", applies = { files = "**/*IntegrationEventHandler.cs" } }
template {
  text = file "yours.cs.tpl",
  path = "{{project_dir}}/{{event}}IntegrationEventHandler.cs",
  rules = { { id = "show", check = function(f) return "attributes=<" .. f.parts.attributes .. "> members=<" .. f.parts.members .. ">" end } },
}
