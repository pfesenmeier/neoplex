-- Installs Neoplex as the clipboard provider, unless the user set one.
-- Copy and paste go to the attached Neoplex UI over RPC; with no Neoplex
-- attached (a terminal --remote-ui), they fall back to pbcopy and pbpaste.
-- Arguments: the RPC method names for set and get.
local set_method, get_method = ...
if vim.g.clipboard ~= nil then return end
local function gui_chan()
  for _, ui in ipairs(vim.api.nvim_list_uis()) do
    local ok, info = pcall(vim.api.nvim_get_chan_info, ui.chan)
    if ok and info.client and info.client.name == 'neoplex' then return ui.chan end
  end
end
local function copy(lines, regtype)
  local chan = gui_chan()
  if chan then
    vim.rpcrequest(chan, set_method, lines, regtype)
  else
    local text = table.concat(lines, '\n')
    vim.system({ 'pbcopy' }, { stdin = text }):wait()
  end
end
local function paste()
  local chan = gui_chan()
  if chan then return vim.rpcrequest(chan, get_method) end
  local out = vim.system({ 'pbpaste' }, { text = true }):wait().stdout or ''
  return { vim.split(out, '\n', { plain = true }), '' }
end
vim.g.clipboard = {
  name = 'neoplex',
  copy = { ['+'] = copy, ['*'] = copy },
  paste = { ['+'] = paste, ['*'] = paste },
  cache_enabled = 0,
}
