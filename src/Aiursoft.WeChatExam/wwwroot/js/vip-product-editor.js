document.addEventListener('DOMContentLoaded', () => {
    const type = document.getElementById('vipTypeSelect');
    if (type) {
        const updateTargetSections = () => {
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
                if (!selected) field.value = '';
            }
        };
        type.addEventListener('change', updateTargetSections);
        updateTargetSections();
    }

    const nameInput = document.getElementById('Name');
    const nameCount = document.getElementById('productNameCount');
    const yuanInput = document.getElementById('priceYuanInput');
    const fenInput = document.getElementById('PriceInFen');
    const fenHint = document.getElementById('priceFenHint');
    const daysInput = document.getElementById('DurationDays');
    const limitInput = document.getElementById('MaxPurchasesPerUser');

    const previewName = document.getElementById('previewName');
    const previewPrice = document.getElementById('previewPrice');
    const previewDuration = document.getElementById('previewDuration');
    const previewDailyPrice = document.getElementById('previewDailyPrice');
    const previewLimitBadge = document.getElementById('previewLimitBadge');
    const previewHighDailyWarning = document.getElementById('previewHighDailyWarning');

    const syncFenFromYuan = () => {
        if (!yuanInput || !fenInput) return 0;
        const yuan = Number.parseFloat(yuanInput.value);
        const fen = Number.isFinite(yuan) && yuan > 0 ? Math.round(yuan * 100) : 0;
        fenInput.value = fen > 0 ? String(fen) : '';
        if (fenHint) fenHint.textContent = String(fen);
        return fen;
    };

    const updatePreview = () => {
        const fen = syncFenFromYuan();
        const days = daysInput ? Number.parseInt(daysInput.value, 10) : 0;
        const limit = limitInput ? Number.parseInt(limitInput.value, 10) : 0;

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
                previewDailyPrice.textContent = `折合 ¥${dailyYuan.toFixed(2)} / 天`;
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
    };

    for (const el of [nameInput, yuanInput, daysInput, limitInput]) {
        if (!el) continue;
        el.addEventListener('input', updatePreview);
        el.addEventListener('change', updatePreview);
    }

    document.querySelectorAll('[data-preset-yuan]').forEach(btn => {
        btn.addEventListener('click', () => {
            if (yuanInput && btn.dataset.presetYuan) yuanInput.value = btn.dataset.presetYuan;
            if (daysInput && btn.dataset.presetDays) daysInput.value = btn.dataset.presetDays;
            if (limitInput) limitInput.value = btn.dataset.presetLimit ?? '';
            updatePreview();
        });
    });

    const form = fenInput?.closest('form');
    if (form) {
        form.addEventListener('submit', syncFenFromYuan);
    }

    updatePreview();
});
