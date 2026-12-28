script { title = "fixed", type = "template", applies = { files = "**/*IntegrationEventHandler.cs" } }
template {
  text = file "fixed.cs.tpl",
  path = "{{project_dir}}/{{event}}IntegrationEventHandler.cs",
  rules = { { id = "show", check = function(f) return "class=<" .. f.parts.classAttributes .. "> base=<" .. f.parts.base .. "> before=<" .. f.parts.before .. "> after=<" .. f.parts.after .. ">" end } },
}
