-- Tells a UI that draws messages and the cmdline itself (ext_messages) when
-- something inside nvim draws them instead: noice.nvim or nvim's own ui2.
-- Both attach with vim.ui_attach, so nvim sends the same events to them and
-- to the UI; the UI then leaves the drawing to them, so nothing shows twice.
-- Argument: the UI's channel id.
-- Sends 'neoplex.messages_owner' with "noice", "ui2" or "" whenever that
-- changes, and returns the current one. Plugin managers load noice late
-- (lazy.nvim's VeryLazy), so it checks again on later events too.
local chan = ...

local function owner()
  if package.loaded['noice'] then return 'noice' end
  local ui2 = package.loaded['vim._core.ui2']
  if type(ui2) == 'table' and type(ui2.cfg) == 'table' and ui2.cfg.enable ~= false then return 'ui2' end
  return ''
end

local last = owner()
if chan and chan > 0 then
  local group = vim.api.nvim_create_augroup('neoplex.messages.' .. chan, {})
  local function check()
    local now = owner()
    if now == last then return end
    last = now
    if not pcall(vim.rpcnotify, chan, 'neoplex.messages_owner', now) then
      vim.api.nvim_del_augroup_by_id(group)
    end
  end
  vim.api.nvim_create_autocmd({ 'VimEnter', 'UIEnter', 'CmdlineEnter', 'BufEnter' }, { group = group, callback = check })
  vim.api.nvim_create_autocmd('User', { group = group, pattern = { 'VeryLazy', 'LazyDone' }, callback = check })
  vim.api.nvim_create_autocmd('VimEnter', {
    group = group,
    callback = function() vim.defer_fn(check, 1000) end,
  })
end
return last
