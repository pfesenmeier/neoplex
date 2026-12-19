-- Relay: pipes this process's stdin and stdout to a running nvim server's
-- socket, so a client that can't reach the socket (Windows, into a WSL container) can
-- start the relay where the socket is and talk RPC over its stdio.
--
-- Run by stock nvim, nothing to install:
--   nvim --clean --headless -l relay.lua <address> [retry_ms]
-- or with the code passed in, as Neoplex does over wslc exec:
--   nvim --clean --headless --cmd "lua loadstring(<code>)(<address>, <retry_ms>)"
--
-- <address> is a Unix socket path or host:port. A server :restart just
-- started may not be listening yet, so connecting is retried for retry_ms.
--
-- Protocol: once connected, the relay writes one byte, "K", then only the
-- server's bytes. If it can't connect it writes nothing, prints the reason
-- on stderr and exits 2. When the server closes the socket the relay exits
-- 3 if the address still accepts connections (the server is alive, it
-- detached this client) and 0 if not. When stdin closes it exits 0.

-- Discovery should not offer this transport process as an editor.
vim.g.neoplex_helper = true
local uv = vim.uv
local address, retry_ms
if select('#', ...) > 0 then
  address, retry_ms = ...
else
  address, retry_ms = _G.arg[1], _G.arg[2]
end
retry_ms = tonumber(retry_ms) or 0

local EXIT_CANT_CONNECT, EXIT_STILL_LISTENING = 2, 3

local function fail(message)
  io.stderr:write('neoplex relay: ' .. message .. '\n')
  os.exit(EXIT_CANT_CONNECT)
end

if not address or address == '' then
  fail('no address given')
end

local host, port = address:match('^(.*):(%d+)$')
if host and (host:find('/', 1, true) or host == '') then
  host = nil
end

-- One connect attempt. Returns the handle, or nil and the error.
local function connect_once()
  local handle = host and uv.new_tcp() or uv.new_pipe(false)
  local finished, err = false, nil
  local function done(e)
    err, finished = e, true
  end
  if host then
    local ip = host:gsub('^%[(.*)%]$', '%1')
    if ip == 'localhost' then
      ip = '127.0.0.1'
    end
    handle:connect(ip, tonumber(port), done)
  else
    handle:connect(address, done)
  end
  vim.wait(5000, function() return finished end, 1)
  if finished and not err then
    if host then
      handle:nodelay(true)
    end
    return handle
  end
  handle:close()
  return nil, err or 'timed out'
end

local deadline = uv.now() + retry_ms
local socket, err
while true do
  socket, err = connect_once()
  if socket or uv.now() >= deadline then
    break
  end
  vim.wait(50)
end
if not socket then
  fail(('could not connect to %s: %s'):format(address, err))
end

local stdin, stdout = uv.new_pipe(false), uv.new_pipe(false)
stdin:open(0)
stdout:open(1)

local exit_code
local function finish(code)
  if exit_code == nil then
    exit_code = code
  end
end

stdout:write('K')

socket:read_start(function(read_err, data)
  if data then
    stdout:write(data)
  else
    finish(read_err and 1 or 'server closed')
  end
end)

stdin:read_start(function(_, data)
  if data then
    socket:write(data)
  else
    finish(0)
  end
end)

vim.wait(math.huge, function() return exit_code ~= nil end, 10)

if exit_code == 'server closed' then
  socket:close()
  -- A server that detached this client is still listening; a quit or
  -- crashed one is not. Give a quitting server a moment to close its socket.
  vim.wait(100)
  local probe = connect_once()
  if probe then
    probe:close()
    exit_code = EXIT_STILL_LISTENING
  else
    exit_code = 0
  end
end

-- Let the last bytes reach stdout before exiting.
local flushed = false
stdout:shutdown(function() flushed = true end)
vim.wait(1000, function() return flushed end, 1)
os.exit(exit_code)
