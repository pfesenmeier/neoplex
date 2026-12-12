-- Opens files, as :drop does. Arguments: the paths.
for _, path in ipairs({...}) do
  vim.cmd('drop ' .. vim.fn.fnameescape(path))
end
