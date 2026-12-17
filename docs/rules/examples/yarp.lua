-- YARP из своей секции (ReverseProxyConfiguration, не в форме Routes + Clusters).
-- override — встроенный разбор маршрутов шлюзов выключен: шлюзы связывает только это правило.
override "yarp"

for _, gw in ipairs(els { kind = "gateway" }) do
  for _, file in ipairs(gw:files "appsettings*.json") do
    local proxy = json(file).ReverseProxyConfiguration
    if proxy then
      for name, cluster in pairs(proxy.Clusters or {}) do
        for _, dest in pairs(cluster.Destinations or {}) do
          relate(gw, host(dest.Address), { kind = "proxy", title = name })
        end
      end
    end
  end
end
