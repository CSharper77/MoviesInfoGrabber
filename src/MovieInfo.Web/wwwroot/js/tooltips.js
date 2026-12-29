(function () {
    if (window.__movieInfoTooltipsInitialized) return;
    window.__movieInfoTooltipsInitialized = true;

    let tooltipEl = null;
    let activeTarget = null;
    let showTimer = null;
    let isVisible = false;

    function ensureTooltip() {
        if (tooltipEl && document.body.contains(tooltipEl)) {
            return tooltipEl;
        }
        tooltipEl = document.createElement('div');
        tooltipEl.className = 'app-tooltip';
        tooltipEl.setAttribute('role', 'tooltip');
        tooltipEl.setAttribute('aria-hidden', 'true');
        document.body.appendChild(tooltipEl);
        return tooltipEl;
    }

    function positionTooltip(target) {
        const tip = ensureTooltip();
        const rect = target.getBoundingClientRect();
        const margin = 8;

        // Measure tooltip size
        const tipW = tip.offsetWidth;
        const tipH = tip.offsetHeight;

        let left = rect.left + (rect.width - tipW) / 2;
        left = Math.max(margin, Math.min(left, window.innerWidth - tipW - margin));

        let top = rect.top - tipH - 8;
        if (top < margin) {
            top = rect.bottom + 8;
        }
        if (top + tipH > window.innerHeight - margin) {
            top = Math.max(margin, window.innerHeight - tipH - margin);
        }

        tip.style.left = `${Math.round(left)}px`;
        tip.style.top = `${Math.round(top)}px`;
    }

    function show(target, immediate) {
        if (!target || !target.isConnected) return;
        const text = target.getAttribute('data-tooltip');
        if (!text || !text.trim()) return;

        clearTimeout(showTimer);
        activeTarget = target;

        const reveal = () => {
            if (activeTarget !== target || !target.isConnected) return;
            const currentText = target.getAttribute('data-tooltip');
            if (!currentText || !currentText.trim()) return;

            const tip = ensureTooltip();
            tip.textContent = currentText;
            tip.setAttribute('aria-hidden', 'false');
            positionTooltip(target);
            tip.classList.add('visible');
            isVisible = true;
        };

        if (immediate || isVisible) {
            reveal();
        } else {
            showTimer = setTimeout(reveal, 160);
        }
    }

    function hide() {
        clearTimeout(showTimer);
        activeTarget = null;
        isVisible = false;
        if (tooltipEl) {
            tooltipEl.classList.remove('visible');
            tooltipEl.setAttribute('aria-hidden', 'true');
        }
    }

    document.addEventListener('pointerover', (e) => {
        if (e.pointerType === 'touch') return;
        const target = e.target && e.target.closest ? e.target.closest('[data-tooltip]') : null;
        if (target) {
            if (target !== activeTarget) {
                show(target, false);
            }
        } else if (activeTarget) {
            hide();
        }
    }, true);

    document.addEventListener('pointerout', (e) => {
        if (!activeTarget) return;
        const related = e.relatedTarget && e.relatedTarget.closest
            ? e.relatedTarget.closest('[data-tooltip]')
            : null;
        if (related !== activeTarget) {
            hide();
        }
    }, true);

    document.addEventListener('focusin', (e) => {
        const target = e.target && e.target.closest ? e.target.closest('[data-tooltip]') : null;
        if (target && target.matches(':focus-visible')) {
            show(target, true);
        }
    }, true);

    document.addEventListener('focusout', () => {
        hide();
    }, true);

    document.addEventListener('pointerdown', () => {
        hide();
    }, true);

    document.addEventListener('keydown', (e) => {
        if (e.key === 'Escape') hide();
    }, true);

    window.addEventListener('scroll', hide, true);
    window.addEventListener('resize', hide);
})();
