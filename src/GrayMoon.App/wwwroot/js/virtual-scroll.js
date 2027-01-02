window.grayMoonVirtualScroll = (function () {
    const stateByEl = new WeakMap();

    function invokeScroll(el, state, scrollTop, clientHeight, shifted) {
        state.inflight = true;
        (shifted === null ? state.dotNetRef.invokeMethodAsync('OnVirtualScroll', scrollTop, clientHeight) : state.dotNetRef.invokeMethodAsync('OnVirtualScroll', scrollTop, clientHeight, shifted))
            .catch(function () { })
            .finally(function () {
                state.inflight = false;
                if (state.pending) {
                    var pending = state.pending;
                    state.pending = null;
                    invokeScroll(el, state, pending.scrollTop, pending.clientHeight, pending.shifted);
                }
            });
    }

    function persistScrollTop(state, scrollTop) {
        if (!state.storageKey) {
            return;
        }
        try {
            sessionStorage.setItem(state.storageKey, String(scrollTop));
        } catch (e) {
            /* storage unavailable (e.g. private mode quota) - scroll restore is best-effort */
        }
    }

    function onScroll(ev) {
        var el = ev.currentTarget;
        var state = stateByEl.get(el);
        if (!state || !state.dotNetRef) {
            return;
        }
        if (!state.sizes || el.clientHeight) {
            state.top = el.scrollTop;
        }
        if (state.raf) {
            cancelAnimationFrame(state.raf);
        }
        state.raf = requestAnimationFrame(function () {
            state.raf = 0;
            var scrollTop = el.scrollTop;
            var clientHeight = el.clientHeight;
            if (state.sizes && !clientHeight) {
                return;
            }
            persistScrollTop(state, scrollTop);
            if (state.inflight) {
                state.pending = { scrollTop: scrollTop, clientHeight: clientHeight, shifted: state.shifted };
                return;
            }
            invokeScroll(el, state, scrollTop, clientHeight, state.shifted);
        });
    }

    /*
     * A list that knows better than the person's hand where it goes next says so in data-scroll-to, "3:5200": the third time, to this place.
     * The observer is called after all changes of the same render and before the browser draws them, so the rows and the place change together.
     *
     * A list whose rows come from reading, one part above the other, says two other things. data-scroll-shift: how far the rows in view went down since the list is
     * there; the place goes along, wherever the person scrolled meanwhile. When the list got shorter than the place, the browser is at the new end already, and
     * the place before (state.top) is the one that goes along. It is told back with the place, which is about the rows of that time.
     * data-scroll-row, "2:5200:26": the second time, the row at 5200 that is 26 high has to be in view. While it waits,
     * the same time can get another place, because rows came above; done is done, and then that says nothing.
     *
     * A list with data-scroll-size is also told its height when that changes. While it is hidden it has none and cannot be scrolled:
     * it is told nothing then, and all of the above waits until it is shown.
     */
    function shiftOf(el) {
        var shift = el.getAttribute('data-scroll-shift');
        return shift === null ? null : parseFloat(shift);
    }

    function onPlace(records) {
        var el = records[0].target;
        place(el, stateByEl.get(el));
    }

    /* Called after the layout and before the browser draws. */
    function onSize(records) {
        var el = records[0].target;
        var state = stateByEl.get(el);
        if (!el.isConnected) {
            grayMoonVirtualScroll.detach(el);
            return;
        }
        if (el.clientHeight === state.height) {
            return;
        }
        state.height = el.clientHeight;
        if (state.height) {
            place(el, state);
            onScroll({ currentTarget: el });
        }
    }

    function place(el, state) {
        if (state.sizes && !el.clientHeight) {
            return;
        }
        if (state.start !== null) {
            el.scrollTop = state.start;
            state.start = null;
        }
        var to = el.getAttribute('data-scroll-to');
        if (to !== state.to) {
            state.to = to;
            var top = parseFloat((to || '').split(':')[1]);
            if (isFinite(top)) {
                el.scrollTop = top;
            }
        }
        var shift = shiftOf(el);
        if (shift !== state.shifted) {
            var from = el.scrollTop;
            if (from >= el.scrollHeight - el.clientHeight - 1) {
                from = Math.max(from, state.top);
            }
            el.scrollTop = from + shift - state.shifted;
            state.shifted = shift;
        }
        showRow(el, state);
        state.top = el.scrollTop;
    }

    function showRow(el, state) {
        var row = el.getAttribute('data-scroll-row');
        var at = (row || '').split(':');
        if (at[0] === state.row) {
            return;
        }
        state.row = at[0];
        var top = parseFloat(at[1]), height = parseFloat(at[2]);
        if (top < el.scrollTop || top + height > el.scrollTop + el.clientHeight) {
            el.scrollTop = Math.max(0, top - (el.clientHeight - height) / 2);
        }
        // Also when it was in view already: the list cannot know that.
        onScroll({ currentTarget: el });
    }

    return {
        attach: function (tbody, dotNetRef, totalHeight, initialScrollTop, storageKey) {
            if (!tbody || typeof tbody.addEventListener !== 'function') {
                return;
            }
            grayMoonVirtualScroll.detach(tbody);
            var state = {
                dotNetRef: dotNetRef,
                raf: 0,
                totalHeight: totalHeight || 0,
                inflight: false,
                pending: null,
                storageKey: storageKey || null,
                to: tbody.getAttribute('data-scroll-to'),
                shifted: shiftOf(tbody),
                row: '',
                start: (typeof initialScrollTop === 'number' && isFinite(initialScrollTop) && initialScrollTop > 0) ? initialScrollTop : 0,
                height: tbody.clientHeight,
                top: 0,
                places: new MutationObserver(onPlace),
                sizes: tbody.getAttribute('data-scroll-size') === null ? null : new ResizeObserver(onSize)
            };
            state.places.observe(tbody, { attributes: true, attributeFilter: ['data-scroll-to', 'data-scroll-shift', 'data-scroll-row'] });
            stateByEl.set(tbody, state);
            tbody.addEventListener('scroll', onScroll, { passive: true });
            if (state.sizes) {
                state.sizes.observe(tbody);
                if (!state.height) {
                    return;
                }
            }
            place(tbody, state);
            invokeScroll(tbody, state, tbody.scrollTop, tbody.clientHeight, state.shifted);
        },
        setTotalHeight: function (tbody, totalHeight) {
            var state = tbody ? stateByEl.get(tbody) : null;
            if (state) {
                state.totalHeight = totalHeight || 0;
            }
        },
        detach: function (tbody) {
            if (!tbody) {
                return;
            }
            var state = stateByEl.get(tbody);
            if (!state) {
                return;
            }
            tbody.removeEventListener('scroll', onScroll);
            if (state.raf) {
                cancelAnimationFrame(state.raf);
            }
            state.pending = null;
            state.places.disconnect();
            if (state.sizes) {
                state.sizes.disconnect();
            }
            stateByEl.delete(tbody);
        }
    };
})();
