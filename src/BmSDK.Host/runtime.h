#pragma once

namespace runtime {
    void load_dll();
    bool install_process_internal_hook(void* managed_callback);
}
