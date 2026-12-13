-- Runs a command on this server without blocking nvim, so git and jj run
-- where the server is, with its paths and PATH, in a container too
-- (docs/design/server-identity-and-restore.md, Running it).
-- Arguments: a UI's channel id, a request id, the command as a list, and the
-- folder to run it in.
-- When the command ends, sends 'neoplex.run' {id, {code, stdout, stderr}} to
-- that channel. Returns nothing once it has started, or the reason it could not.
local chan, id, cmd, cwd = ...
local ok, err = pcall(vim.system, cmd, { cwd = cwd, text = true }, function(r)
  vim.schedule(function()
    pcall(vim.rpcnotify, chan, 'neoplex.run', id, {
      code = r.code,
      stdout = r.stdout or '',
      stderr = r.stderr or '',
    })
  end)
end)
if not ok then return tostring(err) end
