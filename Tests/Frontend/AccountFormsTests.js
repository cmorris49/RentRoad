"use strict";
load("Tests/Frontend/ImageTestDom.js");
let checks=0;
/** Verifies the real account enhancement without allowing a network submission. */
function check(value,message){if(!value)throw new Error(message);checks++;}
const form=new ImageTestNode("form"),button=new ImageTestNode("button");
form.dataset.accountForm="";button.attrs.type="submit";form.append(button);document.body.append(form);
let valid=false;
form.checkValidity=()=>valid;
runImageSource("wwwroot/js/account-forms.js");
let prevented=false;
form.emit("submit",{preventDefault(){prevented=true;}});
check(!button.disabled&&!form.dataset.submitting,"Invalid forms stay editable");
valid=true;
form.emit("submit",{preventDefault(){prevented=true;}});
check(button.disabled&&form.dataset.submitting==="true","Valid account forms enter submitting state");
check(form.attrs["aria-busy"]==="true","Submitting account forms expose busy state");
form.emit("submit",{preventDefault(){prevented=true;}});
check(prevented,"Duplicate account submissions are prevented");
window.events.pageshow[0]();
check(!button.disabled&&!form.dataset.submitting&&!form.attrs["aria-busy"],"Returning to the page restores editable controls");
window.jQuery=()=>({valid:()=>false});
form.emit("submit",{preventDefault(){prevented=true;}});
check(!button.disabled&&!form.dataset.submitting,"Identity client validation cannot leave a rejected form disabled");
print(checks+" account form checks passed.");
