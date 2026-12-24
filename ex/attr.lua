script { title = "Атрибуты", type = "template", applies = { files = "src/Services/**/*Handler.cs", except = "**/Features/**" } }
template {
  text = file "attr.cs.tpl",
  path = "{{project_dir}}/{{event}}Handler.cs",
  rules = {
    { id = "only-attributes", check = function(f)
        local rest = f.parts.attributes:gsub("%b[]", ""):gsub("//[^\n]*", ""):gsub("%s", "")
        if rest ~= "" then return "Перед Handle допустимы только атрибуты: " .. rest end
      end },
    { id = "no-obsolete", forbid = "[Obsolete", in_part = "attributes", message = "Обработчик устарел" },
  },
}
