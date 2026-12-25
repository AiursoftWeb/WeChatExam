import Uploader from './uploader.js';

function initFileUploads() {
    document.querySelectorAll('[data-file-upload]').forEach(component => {
        if (component.dataset.uploaderInitialized === 'true') {
            return;
        }
        component.dataset.uploaderInitialized = 'true';

        const configEl = component.querySelector('[id^="fileupload-config-"]');
        const config = configEl ? configEl.dataset : component.dataset;

        const fileInputEl = config.fileInputId
            ? document.getElementById(config.fileInputId)
            : component.querySelector('input[type="file"]');
        const progressEl = config.progressId
            ? document.getElementById(config.progressId)
            : component.querySelector('.progress');
        const progressbarEl = config.progressbarId
            ? document.getElementById(config.progressbarId)
            : component.querySelector('.progress-bar');

        let addressInputEl = null;
        if (config.fieldName) {
            const escapedName = typeof CSS !== 'undefined' && typeof CSS.escape === 'function'
                ? CSS.escape(config.fieldName)
                : config.fieldName.replace(/["\\]/g, '\\$&');
            addressInputEl = component.querySelector(`[name="${escapedName}"]`)
                || document.querySelector(`[name="${escapedName}"]`);
        } else {
            addressInputEl = component.querySelector('input[name]');
        }

        new Uploader({
            fileInput: $(fileInputEl),
            progress: $(progressEl),
            progressbar: $(progressbarEl),
            addressInput: $(addressInputEl),
            sizeInMb: Number.parseFloat(config.sizeInMb),
            validExtensions: (config.validExtensions || '').split(' ').filter(Boolean),
            uploadUrl: config.uploadUrl
        }).init({
            messages: {
                'default': config.msgDefault || 'Drag and drop a file here or click',
                'replace': config.msgReplace || 'Drag and drop or click to replace',
                'remove': config.msgRemove || 'Remove',
                'error': config.msgError || 'Ooops, something wrong happended.'
            },
            error: {
                'fileSize': config.errFileSize || 'The file size is too big ({{ value }} max).',
                'minWidth': config.errMinWidth || 'The image width is too small ({{ value }}px min).',
                'maxWidth': config.errMaxWidth || 'The image width is too big ({{ value }}px max).',
                'minHeight': config.errMinHeight || 'The image height is too small ({{ value }}px min).',
                'maxHeight': config.errMaxHeight || 'The image height is too big ({{ value }}px max).',
                'imageFormat': config.errImageFormat || 'The image format is not allowed ({{ value }} only).',
                'fileExtension': config.errFileExtension || 'The file is not allowed ({{ value }} only).'
            }
        });
    });
}

if (document.readyState === 'complete') {
    initFileUploads();
} else {
    window.addEventListener('load', initFileUploads);
}
