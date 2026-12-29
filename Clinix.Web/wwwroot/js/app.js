// Small behaviours for pages that render without a live connection, such as
// sign-in. Kept in a file because the content security policy blocks inline scripts.
(() => {
    'use strict';

    // One listener for the document, so it keeps working after Blazor swaps the page.
    document.addEventListener('click', (event) => {
        const toggle = event.target.closest('[data-toggle-password]');
        if (toggle) {
            const input = document.getElementById(toggle.dataset.togglePassword);
            if (!input) return;

            const show = input.type === 'password';
            input.type = show ? 'text' : 'password';
            toggle.setAttribute('aria-pressed', String(show));
            toggle.setAttribute('aria-label', show ? 'Hide password' : 'Show password');
            return;
        }

        if (event.target.closest('[data-print]')) {
            window.print();
            return;
        }

        if (event.target.closest('[data-dismiss-error]')) {
            document.getElementById('blazor-error-ui').style.display = 'none';
        }
    });

    window.clinix = {
        setSidebarCollapsed: (collapsed) =>
            document.body.classList.toggle('sidebar-collapsed', collapsed)
    };
})();
