-- Where this server is working: its cwd, and the git or jj repo around it
-- (docs/design/server-identity-and-restore.md). Reads files only, so it is
-- quick and never starts a process.
-- Argument: a UI's channel id, or nothing. With a channel, also sends
-- 'neoplex.identity' to it whenever the global cwd changes.
-- Returns {pid, active, cwd, home, root, main, vcs, repo, worktree, ref}; keys
-- that don't apply are missing. main is the main checkout's folder (for a
-- bare git repo, the repo folder itself), which new worktrees go next to.
local chan = ...
local uv = vim.uv
local fs = vim.fs

local function read(path)
  local f = io.open(path, 'rb')
  if not f then return nil end
  local text = f:read('*a')
  f:close()
  return vim.trim(text)
end

local function kind(path)
  local stat = uv.fs_stat(path)
  return stat and stat.type
end

local function real(path)
  return fs.normalize(uv.fs_realpath(path) or path)
end

-- A path from a git or jj pointer file, relative to the folder the file is in.
local function resolve(base, path)
  if path:match('^/') or path:match('^%a:[/\\]') or path:match('^[/\\][/\\]') then return real(path) end
  return real(fs.joinpath(base, path))
end

-- 'main' for a branch, a short sha for a detached HEAD.
local function head_ref(git_dir)
  local head = read(fs.joinpath(git_dir, 'HEAD'))
  if not head then return nil end
  local branch = head:match('^ref:%s*refs/heads/(.+)$')
  if branch then return branch end
  local other = head:match('^ref:%s*(.+)$')
  if other then return other end
  return head:sub(1, 7)
end

local function git(root, info)
  info.vcs = 'git'
  info.main = root
  local dot = fs.joinpath(root, '.git')
  if kind(dot) == 'directory' then
    info.repo = fs.basename(root)
    info.ref = head_ref(dot)
    return
  end
  -- A worktree or submodule: .git is a file that says where the real one is.
  local pointer = (read(dot) or ''):match('^gitdir:%s*(.+)$')
  if not pointer then
    info.repo = fs.basename(root)
    return
  end
  local git_dir = resolve(root, pointer)
  info.ref = head_ref(git_dir)
  local common = read(fs.joinpath(git_dir, 'commondir'))
  if not common then
    -- A submodule: its own repo.
    info.repo = fs.basename(root)
    return
  end
  common = resolve(git_dir, common)
  local name = fs.basename(common)
  -- <main>/.git names the repo after <main>; a bare repo foo.git after itself.
  info.main = name == '.git' and fs.dirname(common) or common
  info.repo = name == '.git' and fs.basename(info.main) or (name:gsub('%.git$', ''))
  info.worktree = fs.basename(root)
end

local function jj(root, info)
  info.vcs = 'jj'
  info.main = root
  local repo = fs.joinpath(root, '.jj', 'repo')
  if kind(repo) == 'directory' then
    info.repo = fs.basename(root)
    return
  end
  -- Another workspace: .jj/repo is a file holding the path of <main>/.jj/repo.
  local pointer = read(repo)
  if pointer and pointer ~= '' then
    info.main = fs.dirname(fs.dirname(resolve(fs.joinpath(root, '.jj'), pointer)))
    info.repo = fs.basename(info.main)
  else
    info.repo = fs.basename(root)
  end
  info.worktree = fs.basename(root)
end

local function identity()
  local cwd = real(vim.fn.getcwd(-1, -1))
  local info = {
    pid = vim.fn.getpid(),
    active = vim.v.useractive,
    cwd = cwd,
    home = fs.normalize(uv.os_homedir() or ''),
  }
  -- The nearest folder with .jj or .git; jj wins when a folder has both.
  local dir = cwd
  while dir do
    if kind(fs.joinpath(dir, '.jj')) == 'directory' then
      info.root = dir
      jj(dir, info)
      break
    elseif kind(fs.joinpath(dir, '.git')) then
      info.root = dir
      git(dir, info)
      break
    end
    local parent = fs.dirname(dir)
    dir = parent ~= dir and parent or nil
  end
  return info
end

if chan and chan > 0 then
  local group = vim.api.nvim_create_augroup('neoplex.identity.' .. chan, {})
  vim.api.nvim_create_autocmd('DirChanged', {
    group = group,
    pattern = { 'global', 'tabpage' },
    callback = function()
      if not pcall(vim.rpcnotify, chan, 'neoplex.identity', identity()) then
        vim.api.nvim_del_augroup_by_id(group)
      end
    end,
  })
end

return identity()
