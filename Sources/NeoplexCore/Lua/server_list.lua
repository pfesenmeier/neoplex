-- Servers and SSH hosts, the same lists :connect with no argument shows.
local ok, ssh = pcall(require, 'vim.net._ssh')
local hosts = ok and ssh.get_hosts() or {}
return {vim.fn.serverlist({info = true}), hosts}
