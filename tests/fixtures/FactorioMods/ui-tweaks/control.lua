if remote.interfaces["logistics"] then
  remote.call("logistics", "get_crate_filled_event")
end
