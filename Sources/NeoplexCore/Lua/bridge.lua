-- Bridge: Unix sockets in a WSL distro that lead to nvim servers on Windows,
-- so nvim in the distro can :connect to them.
-- Windows Neoplex only; the Mac app doesn't send it.
--
-- Run by the distro's own nvim, nothing to install:
--   nvim --clean --headless --cmd "lua loadstring(<code>)(<nvim.exe>, <relay>)"
-- <nvim.exe> is the Windows nvim as the distro sees it (/mnt/c/.../nvim.exe),
-- and <relay> is relay.lua in base64. For each connection the bridge starts
-- nvim.exe, through WSL interop, running relay.lua to the server's pipe, and
-- copies bytes both ways. Using nvim.exe as the relay means nothing new is
-- installed on Windows either, and errors follow relay.lua's protocol.
--
-- Sockets go in $XDG_RUNTIME_DIR/neoplex/win/, named like the pipe
-- (nvim.4242.0). nvim's own serverlist({peer = true}) searches that tree,
-- so they show in :connect's completion with no further help.
--
-- Protocol, one line each way per message:
--   stdin   add <name>      serve a socket for //./pipe/<name>
--           remove <name>   stop serving it
--   stdout  dir <path>      once, at start: where the sockets go
--           ok <name>       the socket for <name> is listening
--           err <name> <why>
-- When stdin closes (Neoplex quit or let go) every socket is removed and the
-- bridge exits.

-- Discovery should not offer this transport process as an editor.
vim.g.neoplex_helper = true
local uv = vim.uv
local nvim_exe, relay = ...

local runtime = vim.env.XDG_RUNTIME_DIR
if not runtime or runtime == '' then
  runtime = '/tmp/neoplex-' .. uv.getuid()
end
local dir = runtime .. '/neoplex/win'
vim.fn.mkdir(dir, 'p', tonumber('700', 8))

local stdout = uv.new_pipe(false)
stdout:open(1)
local function say(line)
  stdout:write(line .. '\n')
end

local servers = {} -- name -> listening pipe handle

local function relay_args(name)
  local address = vim.base64.encode('//./pipe/' .. name)
  return {
    '--clean', '--headless', '--cmd',
    ("lua loadstring(vim.base64.decode('%s'), 'relay.lua')(vim.base64.decode('%s'), 0)"):format(relay, address),
  }
end

-- One client of a socket: start the relay, wait for its "K", then copy.
local function serve(client, name)
  local to_relay, from_relay = uv.new_pipe(false), uv.new_pipe(false)
  local closed = false
  local function close_all()
    if closed then
      return
    end
    closed = true
    for _, h in ipairs({ client, to_relay, from_relay }) do
      if not h:is_closing() then
        h:close()
      end
    end
  end
  local process
  process = uv.spawn(nvim_exe, { args = relay_args(name), stdio = { to_relay, from_relay, nil } }, function()
    -- Output may still be buffered; from_relay's end of file closes the rest.
    if process and not process:is_closing() then
      process:close()
    end
  end)
  if not process then
    close_all()
    return
  end
  local started = false
  from_relay:read_start(function(_, data)
    if not data then
      return close_all()
    end
    if not started then
      -- The relay says "K" once it has reached the pipe, else exits without it.
      if data:sub(1, 1) ~= 'K' then
        return close_all()
      end
      started = true
      data = data:sub(2)
      client:read_start(function(_, bytes)
        if bytes then
          to_relay:write(bytes)
        else
          close_all()
        end
      end)
    end
    if #data > 0 then
      client:write(data)
    end
  end)
end

local function remove(name)
  local server = servers[name]
  if not server then
    return
  end
  servers[name] = nil
  server:close()
  uv.fs_unlink(dir .. '/' .. name)
end

local function add(name)
  if servers[name] then
    return say('ok ' .. name)
  end
  local path = dir .. '/' .. name
  -- A socket file left by a bridge that crashed refuses bind.
  uv.fs_unlink(path)
  local server = uv.new_pipe(false)
  local ok, err = server:bind(path)
  if ok then
    ok, err = server:listen(16, function(listen_err)
      if listen_err then
        return
      end
      local client = uv.new_pipe(false)
      if server:accept(client) then
        serve(client, name)
      else
        client:close()
      end
    end)
  end
  if not ok then
    server:close()
    return say(('err %s %s'):format(name, tostring(err)))
  end
  uv.fs_chmod(path, tonumber('600', 8))
  servers[name] = server
  say('ok ' .. name)
end

local stdin = uv.new_pipe(false)
stdin:open(0)
local buffer, finished = '', false
stdin:read_start(function(_, data)
  if not data then
    finished = true
    return
  end
  buffer = buffer .. data
  while true do
    local line, rest = buffer:match('^([^\n]*)\n(.*)$')
    if not line then
      break
    end
    buffer = rest
    local command, name = line:match('^(%S+)%s+(%S+)')
    -- A pipe name only, never a path.
    if name and name:match('^[%w._-]+$') then
      if command == 'add' then
        add(name)
      elseif command == 'remove' then
        remove(name)
      end
    end
  end
end)

say('dir ' .. dir)
vim.wait(math.huge, function() return finished end, 50)

local names = vim.tbl_keys(servers)
for _, name in ipairs(names) do
  remove(name)
end
local flushed = false
stdout:shutdown(function() flushed = true end)
vim.wait(1000, function() return flushed end, 1)
os.exit(0)
