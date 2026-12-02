#include <assert.h>
#include <stdio.h>

#include "nl_acquisition.h"
#include "zlg_ecat_master.h"

int main(void)
{
    nl_acquisition_snapshot_t snapshot;
    nl_acquisition_t *context = nl_acquisition_create();

    assert(context != NULL);
    assert(nl_acquisition_get_snapshot(context, &snapshot) == ZLG_ECAT_OK);
    assert(snapshot.state == NL_ACQUISITION_STOPPED);
    assert(nl_acquisition_open(context, 0u, 0u, "default_eni.xml") ==
           ZLG_ECAT_ERR_UNAVAILABLE);
    assert(nl_acquisition_get_snapshot(context, &snapshot) == ZLG_ECAT_OK);
    assert(snapshot.state == NL_ACQUISITION_ERROR);
    assert(snapshot.driver_error == ZLG_ECAT_ERR_UNAVAILABLE);
    nl_acquisition_destroy(context);
    puts("acquisition adapter tests passed");
    return 0;
}
