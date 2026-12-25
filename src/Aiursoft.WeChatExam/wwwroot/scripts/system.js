(() => {
    function initSystemRestart() {
        const restartButton = document.querySelector('#restartConfirmModal .btn-restart');
        if (!restartButton) {
            return;
        }

        function getLocalizedText(dataValue, locKey, defaultText) {
            if (dataValue) {
                return dataValue;
            }
            const el = document.querySelector(`#loc-data span[data-key="${locKey}"]`);
            return el && el.textContent ? el.textContent : defaultText;
        }

        const restartingText = getLocalizedText(restartButton.dataset.restartingText, 'restarting', 'Restarting...');
        const reloadingText = getLocalizedText(restartButton.dataset.reloadingText, 'reloading', 'Reloading page...');

        function startTimer(duration, displayElement) {
            let timer = duration;
            displayElement.textContent = `${restartingText} (${timer}s)`;
            const interval = setInterval(() => {
                timer--;
                displayElement.textContent = `${restartingText} (${timer}s)`;
                if (timer <= 0) {
                    clearInterval(interval);
                    displayElement.textContent = reloadingText;
                }
            }, 1000);
        }

        restartButton.addEventListener('click', () => {
            fetch('/System/Shutdown', {
                method: 'POST'
            }).catch(error => console.error('Error sending shutdown request:', error));

            restartButton.disabled = true;
            const cancelButton = document.querySelector('#restartConfirmModal .btn-secondary');
            if (cancelButton) {
                cancelButton.disabled = true;
            }
            startTimer(10, restartButton);
            setTimeout(() => {
                window.location.reload();
            }, 10000);
        });
    }

    if (document.readyState === 'loading') {
        document.addEventListener('DOMContentLoaded', initSystemRestart);
    } else {
        initSystemRestart();
    }
})();
