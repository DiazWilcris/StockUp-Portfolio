window.stockUpWorkspaceMenu = {
    setOpen(dialog, open) {
        if (open && !dialog.open) {
            dialog.showModal();
        } else if (!open && dialog.open) {
            dialog.close();
        }
    }
};
