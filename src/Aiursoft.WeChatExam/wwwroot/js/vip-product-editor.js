document.addEventListener('DOMContentLoaded', () => {
    const type = document.getElementById('vipTypeSelect');
    const bundleSection = document.getElementById('bundleSection');
    const bundleSearch = document.getElementById('bundleTargetSearch');
    const bundleSelectedCount = document.getElementById('bundleSelectedCount');
    const bundleOptions = bundleSection
        ? Array.from(bundleSection.querySelectorAll('[data-bundle-option]'))
        : [];
    const bundleCheckboxes = bundleSection
        ? Array.from(bundleSection.querySelectorAll('input[type="checkbox"]'))
        : [];

    const updateTargetSections = () => {
        if (!type) return;
        for (const [sectionId, fieldId, selectedType] of [
            ['categorySection', 'TotalCategoryId', type.dataset.courseType],
            ['institutionSection', 'InstitutionId', type.dataset.institutionType]
        ]) {
            const section = document.getElementById(sectionId);
            const field = document.getElementById(fieldId);
            if (!section || !field) continue;
            const selected = type.value === selectedType;
            section.hidden = !selected;
            field.required = selected;
            if (!selected && !field.disabled) field.value = '';
        }
        if (bundleSection) {
            const isBundle = type.value === type.dataset.bundleType;
            bundleSection.hidden = !isBundle;
            if (!isBundle) {
                for (const cb of bundleCheckboxes) {
                    if (!cb.disabled) cb.checked = false;
                }
            }
        }
    };

    const filterBundleOptions = () => {
        if (!bundleSearch) return;
        const keyword = bundleSearch.value.trim().toLowerCase();
        for (const option of bundleOptions) {
            const title = (option.dataset.bundleOption || '').toLowerCase();
            option.hidden = keyword.length > 0 && !title.includes(keyword);
        }
    };

    const nameInput = document.getElementById('Name');
    const nameCount = document.getElementById('productNameCount');
    const yuanInput = document.getElementById('priceYuanInput');
    const fenInput = document.getElementById('PriceInFen');
    const fenHint = document.getElementById('priceFenHint');
    const daysInput = document.getElementById('DurationDays');
    const limitInput = document.getElementById('MaxPurchasesPerUser');
    const refDiscountYuanInput = document.getElementById('referralDiscountYuanInput');
    const refDiscountFenInput = document.getElementById('ReferralDiscountInFen');
    const refRewardYuanInput = document.getElementById('referralRewardYuanInput');
    const refRewardFenInput = document.getElementById('ReferralRewardInFen');

    const previewName = document.getElementById('previewName');
    const previewPrice = document.getElementById('previewPrice');
    const previewDuration = document.getElementById('previewDuration');
    const previewDailyPrice = document.getElementById('previewDailyPrice');
    const previewLimitBadge = document.getElementById('previewLimitBadge');
    const previewBundleTargets = document.getElementById('previewBundleTargets');
    const previewReferralBadge = document.getElementById('previewReferralBadge');
    const previewHighDailyWarning = document.getElementById('previewHighDailyWarning');

    const syncFen = (source, target, allowZero) => {
        if (!source || !target) return 0;
        const yuan = Number.parseFloat(source.value);
        const fen = Number.isFinite(yuan) && (allowZero ? yuan >= 0 : yuan > 0)
            ? Math.round(yuan * 100)
            : 0;
        target.value = allowZero ? String(fen) : (fen > 0 ? String(fen) : '');
        return fen;
    };

    const syncAllFen = () => {
        const fen = syncFen(yuanInput, fenInput, false);
        if (fenHint) fenHint.textContent = String(fen);
        const refDiscountFen = syncFen(refDiscountYuanInput, refDiscountFenInput, true);
        const refRewardFen = syncFen(refRewardYuanInput, refRewardFenInput, true);
        return { fen, refDiscountFen, refRewardFen };
    };

    const updatePreview = () => {
        const { fen, refDiscountFen, refRewardFen } = syncAllFen();
        const days = daysInput ? Number.parseInt(daysInput.value, 10) : 0;
        const limit = limitInput ? Number.parseInt(limitInput.value, 10) : 0;
        const isBundle = Boolean(type && type.value === type.dataset.bundleType);
        const selectedNames = isBundle
            ? bundleCheckboxes.filter(cb => cb.checked).map(cb => cb.dataset.targetTitle || '').filter(Boolean)
            : [];

        if (bundleSelectedCount) {
            bundleSelectedCount.textContent = `已选 ${selectedNames.length} 项`;
        }

        if (nameInput && nameCount) {
            const len = Array.from(nameInput.value.trim()).length;
            nameCount.textContent = `${len} / 20`;
            nameCount.classList.toggle('text-danger', len > 20);
            nameCount.classList.toggle('text-muted', len <= 20);
        }

        if (previewName && nameInput) {
            const trimmed = nameInput.value.trim();
            previewName.textContent = trimmed || '未命名套餐';
        }

        if (previewPrice) {
            previewPrice.textContent = `¥${(fen / 100).toFixed(2)}`;
        }

        if (previewDuration) {
            previewDuration.textContent = Number.isFinite(days) && days > 0 ? `有效期 ${days} 天` : '有效期待填写';
        }

        if (previewDailyPrice) {
            if (fen > 0 && Number.isFinite(days) && days > 0) {
                const dailyYuan = (fen / 100) / days;
                if (isBundle && selectedNames.length >= 2) {
                    const perItemDailyYuan = dailyYuan / selectedNames.length;
                    previewDailyPrice.textContent = `折合 ¥${dailyYuan.toFixed(2)} / 天（每项约 ¥${perItemDailyYuan.toFixed(2)} / 天）`;
                } else {
                    previewDailyPrice.textContent = `折合 ¥${dailyYuan.toFixed(2)} / 天`;
                }
                if (previewHighDailyWarning) previewHighDailyWarning.hidden = dailyYuan <= 5;
            } else {
                previewDailyPrice.textContent = '折合 -- / 天';
                if (previewHighDailyWarning) previewHighDailyWarning.hidden = true;
            }
        }

        if (previewLimitBadge) {
            if (Number.isFinite(limit) && limit >= 1) {
                previewLimitBadge.textContent = `每人限购 ${limit} 次`;
                previewLimitBadge.hidden = false;
            } else {
                previewLimitBadge.hidden = true;
            }
        }

        if (previewBundleTargets) {
            if (isBundle && selectedNames.length > 0) {
                previewBundleTargets.textContent = `含：${selectedNames.join(' + ')}`;
                previewBundleTargets.hidden = false;
            } else {
                previewBundleTargets.hidden = true;
            }
        }

        if (previewReferralBadge) {
            if (refDiscountFen > 0 || refRewardFen > 0) {
                previewReferralBadge.textContent = `送 ¥${(refDiscountFen / 100).toFixed(2).replace(/\.00$/, '')} 得 ¥${(refRewardFen / 100).toFixed(2).replace(/\.00$/, '')}`;
                previewReferralBadge.hidden = false;
            } else {
                previewReferralBadge.hidden = true;
            }
        }
    };

    if (type) {
        type.addEventListener('change', () => {
            updateTargetSections();
            updatePreview();
        });
        updateTargetSections();
    }

    if (bundleSearch) {
        bundleSearch.addEventListener('input', filterBundleOptions);
    }

    for (const cb of bundleCheckboxes) {
        cb.addEventListener('change', updatePreview);
    }

    for (const el of [nameInput, yuanInput, daysInput, limitInput, refDiscountYuanInput, refRewardYuanInput]) {
        if (!el) continue;
        el.addEventListener('input', updatePreview);
        el.addEventListener('change', updatePreview);
    }

    document.querySelectorAll('[data-preset-yuan]').forEach(btn => {
        btn.addEventListener('click', () => {
            if (yuanInput && btn.dataset.presetYuan) yuanInput.value = btn.dataset.presetYuan;
            if (daysInput && btn.dataset.presetDays) daysInput.value = btn.dataset.presetDays;
            if (limitInput) limitInput.value = btn.dataset.presetLimit ?? '';
            if (refDiscountYuanInput && btn.dataset.presetRefDiscount !== undefined) {
                refDiscountYuanInput.value = btn.dataset.presetRefDiscount;
            }
            if (refRewardYuanInput && btn.dataset.presetRefReward !== undefined) {
                refRewardYuanInput.value = btn.dataset.presetRefReward;
            }
            updatePreview();
        });
    });

    const form = fenInput?.closest('form');
    if (form) {
        form.addEventListener('submit', syncAllFen);
    }

    filterBundleOptions();
    updatePreview();
});
