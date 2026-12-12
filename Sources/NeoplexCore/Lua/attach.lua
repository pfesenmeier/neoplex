-- Run once a UI attaches. Tells the client when the server exits (a
-- VimLeave notification comes before the channel closes, so a close after
-- it is a normal exit, not a crash) and returns what the server is.
-- Argument: the client's channel id.
local chan = ...
local group = vim.api.nvim_create_augroup('neoplex.leave.' .. chan, {})
vim.api.nvim_create_autocmd('VimLeave', {
  group = group,
  callback = function() pcall(vim.rpcnotify, chan, 'neoplex.leaving', vim.v.exiting or 0) end,
})
return {vim.fn.getpid(), vim.uv.os_gethostname(), vim.v.servername}
