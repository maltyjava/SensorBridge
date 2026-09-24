import logging, time
logging.basicConfig(level=logging.INFO, format='%(levelname)s %(message)s')
from sensors import display
import config

def show_state(label):
    print(label)
    for name, frag in config.DISPLAYS.items():
        state = 'ON' if display.is_display_on(name) else 'off'
        print('  ' + name + ': ' + state)

print('=== Extending all ===')
display._extend_all()
time.sleep(3)
show_state('State after extend:')

print()
print('=== set_exclusive_output(TV) ===')
ok = display.set_exclusive_output('TV')
print('Result: ' + str(ok))
print()
show_state('Final state:')
print('get_active_display: ' + display.get_active_display())
