-- The layout of the current tabpage, for mouse handling: the screen size,
-- cmdheight, mousescroll and each window's position and size.
local wins = {}
for _, w in ipairs(vim.api.nvim_tabpage_list_wins(0)) do
  local i = vim.fn.getwininfo(w)[1]
  local c = vim.api.nvim_win_get_config(w)
  if i and not c.hide then
    wins[#wins + 1] = {i.winrow - 1, i.wincol - 1, i.winbar, i.height, i.width, c.relative ~= ''}
  end
end
return {vim.o.lines, vim.o.columns, vim.o.cmdheight, vim.o.mousescroll, wins}
