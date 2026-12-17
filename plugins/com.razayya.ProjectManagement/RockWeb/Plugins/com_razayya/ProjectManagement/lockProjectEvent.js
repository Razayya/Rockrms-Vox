// Settings panel for the Update Project Lock automation event. There is nothing to configure.
System.register(["vue"], function (exports) {
    "use strict";
    var defineComponent, h;
    return {
        setters: [function (vue) { defineComponent = vue.defineComponent; h = vue.h; }],
        execute: function () {
            exports("default", defineComponent({
                name: "LockProjectEvent",
                props: { modelValue: { type: Object, required: false } },
                emits: ["update:modelValue"],
                setup: function () {
                    return function () {
                        return h("p", "No settings. The project types to lock are listed in the global attribute Locked Project Types.");
                    };
                }
            }));
        }
    };
});
