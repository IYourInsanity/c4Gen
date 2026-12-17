local crate_filled = script.generate_event_name()

remote.add_interface("logistics", {
  request_items = function(surface, items)
    -- ...
  end,
  get_crate_filled_event = function() return crate_filled end,
})

script.on_event(defines.events.on_built_entity, function(event) end)
script.on_event({ defines.events.on_tick, defines.events.on_player_created }, function(event) end)
script.on_init(function() end)
