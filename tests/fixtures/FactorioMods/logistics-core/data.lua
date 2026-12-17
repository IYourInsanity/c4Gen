-- Прототипы мода: ящик и рецепт
local constants = require("shared.constants")

data:extend({
  {
    type = "item",
    name = "logistic-crate",
    stack_size = constants.stack,
  },
  {
    type = "recipe",
    name = "logistic-crate",
    ingredients = { { type = "item", name = "iron-plate", amount = 4 } },
    results = { { type = "item", name = "logistic-crate", amount = 1 } },
  },
})

--[[ старый вариант:
data.raw["item"]["wooden-chest"].stack_size = 100
]]
data.raw["item"]["iron-chest"].stack_size = 100
