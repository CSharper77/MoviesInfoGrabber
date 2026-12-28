window.movieInfoPlayer = {
    reloadTrack: function (videoId, trackUrl, lang, label) {
        const video = document.getElementById(videoId);
        if (!video) return;

        // Remove existing tracks cleanly and attach updated VTT track
        const existing = video.querySelectorAll('track');
        existing.forEach(t => t.remove());

        if (trackUrl) {
            const track = document.createElement('track');
            track.kind = 'subtitles';
            track.src = trackUrl;
            track.srclang = lang || 'en';
            track.label = label || 'Subtitle';
            track.default = true;
            video.appendChild(track);

            track.addEventListener('load', () => {
                for (let i = 0; i < video.textTracks.length; i++) {
                    video.textTracks[i].mode = (i === video.textTracks.length - 1) ? 'showing' : 'disabled';
                }
            });
        }

        for (let i = 0; i < video.textTracks.length; i++) {
            video.textTracks[i].mode = (i === video.textTracks.length - 1) ? 'showing' : 'disabled';
        }
    },

    reloadVideoAndTrack: function (videoId, videoUrl, trackUrl, lang, label, autoPlay) {
        const video = document.getElementById(videoId);
        if (!video) return;

        video.src = videoUrl;
        video.load();
        this.reloadTrack(videoId, trackUrl, lang, label);
        if (autoPlay) {
            video.play().catch(() => {});
        }
    },

    releaseVideo: function (videoId) {
        const video = document.getElementById(videoId);
        if (!video) return;

        try {
            video.pause();
            video.querySelectorAll('source').forEach(s => s.remove());
            video.removeAttribute('src');
            video.load();
        } catch (e) {
        }
    },

    restoreVideoSource: function (videoId, videoUrl, trackUrl, lang, label) {
        const video = document.getElementById(videoId);
        if (!video) return;

        video.preload = 'none';
        video.src = videoUrl;
        this.reloadTrack(videoId, trackUrl, lang, label);
    }
};
