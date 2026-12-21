(function () {
    'use strict';

    const amountInput = document.getElementById('AmountInFen');
    const amountPreview = document.getElementById('defaultAmountYuanPreview');
    const searchInput = document.getElementById('couponProductSearch');
    const selectedBadge = document.getElementById('couponSelectedCount');
    const clearBtn = document.getElementById('couponClearAllProducts');
    const cards = Array.from(document.querySelectorAll('[data-coupon-product-card]'));

    if (!amountInput || cards.length === 0) {
        return;
    }

    const fmtYuan = (fen) => `¥${(fen / 100).toFixed(2)}`;

    const getDefaultFen = () => {
        const raw = amountInput.value.trim();
        if (raw === '') return 0;
        const parsed = parseInt(raw, 10);
        return Number.isNaN(parsed) ? 0 : parsed;
    };

    const updateDefaultPreview = () => {
        if (!amountPreview) return;
        const fen = getDefaultFen();
        amountPreview.textContent = fen >= 0 ? `= ${fmtYuan(fen)}` : '';
    };

    const updateCard = (card) => {
        const checkbox = card.querySelector('[data-product-checkbox]');
        const discountBox = card.querySelector('[data-discount-box]');
        const discountInput = card.querySelector('[data-discount-input]');
        const previewEl = card.querySelector('[data-discount-preview]');
        if (!checkbox || !discountBox || !discountInput || !previewEl) return;

        const priceFen = parseInt(card.dataset.priceFen || '0', 10);
        const checked = checkbox.checked;

        discountBox.classList.toggle('d-none', !checked);
        discountInput.disabled = !checked;
        card.classList.toggle('border-primary', checked);
        card.classList.toggle('shadow-sm', checked);

        if (!checked) {
            previewEl.textContent = '';
            previewEl.className = 'small mt-1';
            return;
        }

        const rawOverride = discountInput.value.trim();
        const isOverride = rawOverride !== '';
        const effectiveFen = isOverride ? parseInt(rawOverride, 10) : getDefaultFen();

        if (Number.isNaN(effectiveFen) || effectiveFen < 0) {
            previewEl.textContent = card.dataset.msgInvalid || 'Invalid amount';
            previewEl.className = 'small mt-1 text-danger fw-semibold';
            return;
        }

        if (effectiveFen > priceFen) {
            const tpl = isOverride
                ? (card.dataset.msgExceedsOverride || 'Exceeds price __PRICE__')
                : (card.dataset.msgExceedsDefault || 'Default exceeds price __PRICE__');
            previewEl.textContent = tpl.replace('__PRICE__', fmtYuan(priceFen));
            previewEl.className = 'small mt-1 text-danger fw-semibold';
            return;
        }

        const payableFen = Math.max(0, priceFen - effectiveFen);
        const tpl = isOverride
            ? (card.dataset.msgOverridePreview || 'Discount __DISCOUNT__ → Pay __PAYABLE__')
            : (card.dataset.msgDefaultPreview || 'Uses default __DISCOUNT__ → Pay __PAYABLE__');
        previewEl.textContent = tpl
            .replace('__DISCOUNT__', fmtYuan(effectiveFen))
            .replace('__PAYABLE__', fmtYuan(payableFen));
        previewEl.className = isOverride
            ? 'small mt-1 text-success fw-semibold'
            : 'small mt-1 text-muted';
    };

    const updateSummary = () => {
        const selectedCount = cards.filter((c) => c.querySelector('[data-product-checkbox]')?.checked).length;
        if (selectedBadge) {
            if (selectedCount === 0) {
                selectedBadge.textContent = selectedBadge.dataset.emptyLabel || 'All products';
                selectedBadge.className = 'badge bg-secondary';
            } else {
                const tpl = selectedBadge.dataset.countLabel || '__COUNT__ selected';
                selectedBadge.textContent = tpl.replace('__COUNT__', String(selectedCount));
                selectedBadge.className = 'badge bg-primary';
            }
        }
        if (clearBtn) {
            clearBtn.classList.toggle('d-none', selectedCount === 0);
        }
    };

    const updateAll = () => {
        updateDefaultPreview();
        cards.forEach(updateCard);
        updateSummary();
    };

    amountInput.addEventListener('input', updateAll);

    cards.forEach((card) => {
        const checkbox = card.querySelector('[data-product-checkbox]');
        const discountInput = card.querySelector('[data-discount-input]');
        checkbox?.addEventListener('change', () => {
            updateCard(card);
            updateSummary();
            if (checkbox.checked && discountInput && discountInput.value.trim() === '') {
                discountInput.focus();
            }
        });
        discountInput?.addEventListener('input', () => updateCard(card));
    });

    if (searchInput) {
        searchInput.addEventListener('input', () => {
            const q = searchInput.value.trim().toLowerCase();
            cards.forEach((card) => {
                const col = card.closest('[data-coupon-product-col]') || card;
                const haystack = (card.dataset.searchText || '').toLowerCase();
                col.classList.toggle('d-none', q !== '' && !haystack.includes(q));
            });
        });
    }

    if (clearBtn) {
        clearBtn.addEventListener('click', () => {
            cards.forEach((card) => {
                const checkbox = card.querySelector('[data-product-checkbox]');
                if (checkbox) checkbox.checked = false;
            });
            updateAll();
        });
    }

    updateAll();
})();
