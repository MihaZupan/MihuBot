(() => {
    const tooltipSelector = '[data-bs-toggle="tooltip"]';

    // Delegation includes controls added by Blazor after the initial render.
    new bootstrap.Tooltip(document.body, {
        selector: tooltipSelector,
        trigger: "hover"
    });

    document.addEventListener("click", event => {
        const element = event.target.closest(tooltipSelector);
        if (element) {
            bootstrap.Tooltip.getInstance(element)?.hide();
        }
    });

    document.addEventListener("click", async event => {
        const button = event.target.closest("[data-copy]");
        if (!button) {
            return;
        }

        await navigator.clipboard.writeText(button.dataset.copy);

        const icon = button.querySelector(".bi");
        icon?.classList.replace("bi-clipboard", "bi-check2");
        setTimeout(() => icon?.classList.replace("bi-check2", "bi-clipboard"), 1500);
    });

    // Blazor can remove a hovered control without firing mouseleave.
    new MutationObserver(records => {
        for (const record of records) {
            for (const node of record.removedNodes) {
                if (!(node instanceof Element) || node.isConnected) {
                    continue;
                }
                if (node.matches(tooltipSelector)) {
                    bootstrap.Tooltip.getInstance(node)?.dispose();
                }
                for (const element of node.querySelectorAll(tooltipSelector)) {
                    bootstrap.Tooltip.getInstance(element)?.dispose();
                }
            }
        }
    }).observe(document.body, { childList: true, subtree: true });
})();
