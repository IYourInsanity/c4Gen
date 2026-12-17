local constants = require("__logistics-core__/shared/constants")

script.on_event(defines.events.on_built_entity, function(event)
  remote.call("logistics", "request_items", event.created_entity.surface, {})
end)
